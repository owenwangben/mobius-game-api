# mobius-game-api

Mobius 遊戲的 LLM 後端代理：遊戲只呼叫這支 API，AI 金鑰只存在伺服器端。

> 目前進度：M4（遊戲接上代理）。裝置註冊、token 驗證、每日額度、全站預算、冪等、稽核 log、熔斷、逾時圈存自動退回都已完成；
> Mobius 遊戲端的 `ProxyNarrative` 已接上這支 API（遊戲 repo 的 `docs/14-backend-proxy.md`）。
> M5（真的 AI）：只在本機執行、不部署雲端；上游接 Groq 免費額度，已實測可用。

## 架構

```
遊戲 ──▶ mobius-api ──▶ 上游 AI（預設 fake-llm；可換成 Anthropic / OpenAI 格式的服務）
              │
              └──▶ PostgreSQL（裝置、每日額度、全站預算、圈存明細、冪等紀錄、稽核 log）
```

一次對話的流程：

1. 驗證裝置 token、檢查請求格式
2. 冪等檢查：同一個 `Idempotency-Key` 已經完成就直接回傳上次的結果
3. **熔斷檢查**：上游最近連續失敗時直接回 503，不圈存、不等逾時
4. **圈存**：預扣裝置 1 次、全站預算「最大可能費用」，寫一筆圈存明細
5. 在伺服器組提示詞 → 呼叫 AI
6. 解析並驗證 AI 回覆（只能引用允許的事實、NPC 不能帶動作）
7. **結算**：依 AI 回報的實際 token 數計費，刪除圈存明細
8. 寫一筆稽核 log（不含玩家輸入原文）

任何一步失敗都會解除圈存並回傳錯誤；遊戲收到非 200 會自動改用離線對話。

## 設計重點

### 圈存 → 結算

呼叫 AI 前不知道實際會花多少，所以比照銀行圈存：先用最大可能費用預扣，拿到實際用量後再結算，多扣的退回。

圈存用「帶條件的單句 UPDATE」，檢查與扣減在同一句 SQL，不需要先 SELECT 再 UPDATE：

```sql
UPDATE device_quota_daily SET reserved = reserved + 1
 WHERE device_id = @d AND quota_date = @t AND used + reserved + 1 <= call_limit
RETURNING call_limit - used - reserved;   -- 沒有回傳任何列 = 額度不足
```

資料表另外加了 `CHECK (used + reserved <= call_limit)`，就算程式有錯，資料庫也不允許超用。

| 結果 | 裝置次數 | 全站費用 |
|---|---|---|
| 成功 | 扣 1 次 | 記實際費用 |
| AI 有回覆但不合規則 | 不扣（玩家沒拿到答案） | 記實際費用（費用已經發生） |
| 上游失敗（逾時、500） | 不扣 | 不記 |
| 請求被取消、未預期例外 | 不扣 | 不記 |

整合測試 `Concurrent_requests_never_exceed_device_quota`：額度 3 次時同時送 10 個請求，剛好 3 個成功、7 個回 429，資料庫的已用次數是 3、圈存是 0。

**圈存明細與逾時退回**：每筆圈存都在 `quota_reservations` 留一列，跟扣減放在同一個交易。程式若在結算前中斷，背景清理（每 30 秒）會把超過 120 秒的圈存退回，額度不會一直卡住。卡住的請求如果之後才完成，會刪不到明細，這時改成「只補記實際使用」，帳仍然是平的（整合測試 `Expired_reservation_is_released_and_late_settlement_still_balances`）。

### 熔斷

上游 AI 連續失敗 5 次（逾時、連不上、HTTP 錯誤）就熔斷 30 秒：

| 狀態 | 行為 |
|---|---|
| 正常（Closed） | 請求照常送往上游 |
| 熔斷（Open） | 直接回 503＋`Retry-After`，不圈存、不呼叫上游；`/health` 回報 `Degraded` |
| 試探（Half-open） | 30 秒後只放一個請求去試；成功就恢復，失敗就再熔斷 30 秒 |

AI 有回覆但內容不合規則，算「上游正常」，不計入失敗次數。熔斷狀態存在各執行個體的記憶體中。

### 稽核 log

每個進到對話流程的請求都寫一筆 `request_log`：結果（`ok`、`rejected`、`upstream_error`、`circuit_open`、`quota_exceeded`、`budget_exceeded`、`cancelled`、`error`）、原因、token 數、費用、耗時。**不存玩家輸入原文，只存字數**。寫入失敗只記錯誤、不影響回應；費用的權威紀錄是 `budget_daily`。

### 冪等

遊戲每次提問產生一個 `Idempotency-Key`，網路逾時重送時帶同一個 key：

| 情況 | 回應 |
|---|---|
| 第一次 | 正常執行；成功就記下回應 |
| 同一個 key 重送，前一次已成功 | 直接回傳記下的回應（header `Idempotent-Replayed: true`），不再呼叫 AI、不再扣額度 |
| 同一個 key 重送，前一次還在處理 | 409 |
| 同一個 key 但請求內容不同 | 422 |
| 前一次失敗 | key 已釋放，可以用同一個 key 重試 |

key 以「裝置＋key」為單位，不同裝置的 key 互不影響。

### 裝置 token

- 註冊時產生 32 bytes 隨機 token，只回傳這一次；資料庫只存 SHA-256。
- 同一個 IP 每小時最多註冊 N 台（預設 5）；用 PostgreSQL advisory lock 讓同一個 IP 的註冊排隊，併發註冊也不會超過上限。
- IP 只存「加鹽雜湊」，不存原始 IP。

## API

路由比照 `api/[controller]/[action]`，業務 API 一律 `POST`。

| 路由 | 驗證 | 用途 |
|---|---|---|
| `POST api/Auth/RegisterDevice` | 不需要 | 註冊裝置、取得 token |
| `POST api/Narrative/NpcTalk` | `Authorization: Bearer mbx_...`＋`Idempotency-Key` | 跟 NPC 對話 |
| `POST api/Narrative/Investigate` | 同上 | 自由調查（把玩家的話轉成最多一個遊戲動作） |
| `GET /health` | 不需要 | 健康檢查：資料庫連線＋熔斷狀態（熔斷中為 `Degraded`） |

| 狀態碼 | 情況 |
|---|---|
| 200 | 成功；回應的 `quota.remainingToday` 是這台裝置今天還剩幾次 |
| 400 | 欄位缺少或格式錯誤、玩家輸入超過 200 字、缺少 `Idempotency-Key` |
| 401 | 沒有 token、token 無效、裝置被封鎖 |
| 409 | 同一個 `Idempotency-Key` 的請求還在處理中 |
| 413 | body 超過 16 KB |
| 422 | 同一個 `Idempotency-Key` 用在不同的請求內容 |
| 429 | 裝置今天的額度用完（`Retry-After` 是距離下一個 UTC 午夜的秒數）；或同一個 IP 註冊太多台 |
| 502 | 上游失敗（HTTP 錯誤、逾時、連不上）或 AI 回覆不合規則；`detail` 寫原因 |
| 503 | 全站今天的 AI 預算用完；或上游熔斷中（`Retry-After` 是距離試探的秒數） |

「每日」以 UTC 日期計算（台灣時間早上 8 點換日）。範例請求見 [`src/MobiusGame.Api/MobiusGame.Api.http`](src/MobiusGame.Api/MobiusGame.Api.http)。

## 需求

- Docker Desktop（已啟動）
- 本機用 F5 執行或跑測試時才需要：.NET 9 SDK

## 用 Docker 執行（整套）

```powershell
Copy-Item .env.example .env   # 再把 POSTGRES_PASSWORD、IP_HASH_SALT 改成自己的值
docker compose up -d --build --force-recreate
```

API 啟動時會自動套用資料庫 migration（`src/MobiusGame.Api/Data/Migrations/*.sql`）。

> 改過程式後重建時請加 `--force-recreate`。開發時遇過兩次：`--build` 重建了映像檔，但容器仍用舊映像檔執行（原因未查明）。可以用 `docker inspect mobius-api --format "{{.Image}}"` 和 `docker images` 比對確認。

| 容器 | 本機 port | 說明 |
|---|---|---|
| `mobius-api` | 8080 | 代理本體 |
| `mobius-db` | 5432 | PostgreSQL 17 |
| `mobius-fake-llm` | 8081 | 假的 AI 服務 |

確認：

```powershell
Invoke-RestMethod http://localhost:8080/health          # 回傳 Healthy
docker exec -it mobius-db psql -U postgres -d mobius -c "select * from device_quota_daily"
```

停止（資料保留在 volume `mobius-db-data`）：

```powershell
docker compose down
```

## 設定

| 設定（`.env`） | 預設 | 說明 |
|---|---|---|
| `POSTGRES_PASSWORD` | （必填） | 資料庫密碼 |
| `IP_HASH_SALT` | （必填，至少 16 字元） | IP 雜湊的鹽 |
| `QUOTA_DEVICE_DAILY_CALLS` | 30 | 每台裝置每天可呼叫次數 |
| `QUOTA_BUDGET_DAILY_USD` | 1.00 | 全站每天 AI 費用上限（美元） |
| `UPSTREAM_*` | fake-llm | 上游 AI 服務，見下方 |

token 單價在 `appsettings.json` 的 `Pricing`（每百萬 token 的美元）。**預設值只是示範**，接真的 AI 服務前要依供應商公告的價格設定。

## 假的 AI 服務（fake-llm）

在玩家輸入裡加上 `[fake:情境]` 就能切換回覆，例如 `"你在哪？[fake:badfact]"`。fake-llm 每次回報 120 input／40 output tokens。

| 情境 | 回覆 | 代理應回 |
|---|---|---|
| `ok`（預設） | 正常 JSON | 200 |
| `fenced` | JSON 包在說明文字和 ```json 區塊裡 | 200 |
| `badfact` | 引用不允許的事實 | 502 |
| `badintent` | NPC 回覆夾帶遊戲動作 | 502 |
| `garbage` | 不是 JSON 的一段話 | 502 |
| `err500` | HTTP 500 | 502 |
| `slow` | 15 秒後才回（代理 10 秒逾時） | 502 |

## 換成真的 AI 服務

在 `.env` 設定（見 `.env.example`），再 `docker compose up -d`：

```
UPSTREAM_FORMAT=anthropic
UPSTREAM_URL=https://api.anthropic.com/v1/messages
UPSTREAM_MODEL=claude-haiku-5-5
UPSTREAM_KEY=<你的金鑰>
```

金鑰直接接在等號後面，不要加 `< >`、引號或空白。

**Groq 免費額度**（OpenAI 格式，範例見 `.env.example`）2026-12-03 實測：`openai/gpt-oss-120b`，回應約 0.8～1.6 秒，JsonMode 不必開。NPC 會照設定說謊、不知道的事回「不知道」、提示注入被拒絕。`Pricing` 仍是示範單價，`budget_daily` 記的是估算值，不是 Groq 的實際收費。

上游回錯誤時，api 的 log 會寫出原因，例如 `Upstream returned HTTP 401: Invalid API Key`；這些內容只寫在伺服器，不回傳給遊戲。

### 防毒軟體或公司網路攔截 HTTPS 時

症狀：上游一律 502 `upstream unreachable`，api 的 log 有
`The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot`。

原因：防毒軟體（例如 Kaspersky）或公司 proxy 用自己的根憑證重新簽發網站憑證；Windows 信任它，容器不信任。

處理：

```powershell
.\scripts\trust-local-ca.ps1                       # 預設找主旨含 Kaspersky 的根憑證；其他請加 -SubjectLike "名稱"
docker compose up -d --force-recreate api
```

腳本會產生 `certs/local/ca-bundle.crt`（映像檔內建 CA＋這張根憑證，只有公開憑證）與 `docker-compose.override.yml`，兩者都只屬於這台電腦、不進 git。要還原就刪掉這兩個檔案再重建 api。

## 本機 F5 執行（只用 Docker 跑資料庫與 fake-llm）

```powershell
docker compose up -d db fake-llm
dotnet user-secrets --project src/MobiusGame.Api set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=mobius;Username=postgres;Password=<.env 裡的密碼>"
dotnet run --project src/MobiusGame.Api
```

瀏覽 `http://localhost:5080/health`。Development 環境的 IP 雜湊鹽在 `appsettings.Development.json`；上游預設是 `http://localhost:8081/v1/messages`（fake-llm）。

## 測試

```powershell
dotnet test   # 需要 Docker：整合測試會用 Testcontainers 啟動一個 PostgreSQL 容器
```

| 類別 | 內容 |
|---|---|
| 單元測試 | 提示詞組裝、回覆解析、回覆驗證、上游呼叫（兩種格式、用量、逾時、錯誤）、熔斷器狀態轉換 |
| 整合測試（真的 PostgreSQL） | 註冊與 token、額度併發、圈存結算的每種結果、全站預算、冪等（重送、處理中、內容不同、失敗釋放）、熔斷、稽核 log、逾時圈存退回與延遲結算、冪等紀錄清理 |

整合測試每個案例使用不同的「今天」，每日額度與預算的資料彼此隔離；時鐘可以手動往前調，用來測逾時。

## 已知限制

- 熔斷狀態存在記憶體，多個執行個體各自判斷，重啟後歸零。
- 全站預算是單一資料列，所有請求的圈存會在這一列上短暫排隊；以這個服務的流量沒有問題，流量大時可以改成分片計數。
- 同一個 IP 的註冊上限依賴 `RemoteIpAddress`；部署在反向代理後面時，需要設定 forwarded headers（M5）。
- 輸入 token 數在呼叫前用「字元數」估計上限；實際用量若略高於估計值，當筆仍會照實際費用記帳。
- 冪等紀錄的重送不寫稽核 log（沒有進到對話流程）。

## 來源說明

提示詞與回覆驗證規則移植自 Mobius 遊戲原專案的 `scripts/ai/llm_narrative.gd` 與 `scripts/ai/response_validator.gd`，提示詞原文照原樣保留。
