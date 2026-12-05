# 設計說明

這份文件說明 mobius-game-api 每個部分為什麼這樣做。快速上手看 [README](../README.md)，設定與疑難排解看 [operations.md](operations.md)。

## 一次對話的流程

```mermaid
sequenceDiagram
    participant G as 遊戲
    participant A as mobius-api
    participant D as PostgreSQL
    participant L as AI 服務

    G->>A: POST api/Narrative/NpcTalk<br/>Bearer token＋Idempotency-Key
    A->>D: 驗證 token（比對 SHA-256）
    A->>D: 冪等：INSERT key ON CONFLICT DO NOTHING
    Note over A: 熔斷器開著 → 直接 503
    A->>D: 交易：扣裝置次數、扣全站預算、寫圈存明細
    A->>L: 伺服器組好的提示詞
    L-->>A: 回覆＋token 用量
    Note over A: 解析並驗證回覆
    A->>D: 交易：刪圈存明細、圈存轉實際使用
    A->>D: 寫稽核 log、記下冪等回應
    A-->>G: 200 {text, citedFacts, quota}
```

任何一步失敗都會退回圈存，回傳對應的錯誤碼。遊戲收到非 200 一律改用離線對話，所以代理的錯誤不會讓遊戲卡住。

## 1. 圈存→結算

呼叫 AI 之前不知道這次會用掉多少 token，所以比照銀行圈存：先預扣「最大可能費用」，拿到實際用量再結算，多扣的退回。

### 為什麼用單句 UPDATE

先 `SELECT` 檢查額度、再 `UPDATE` 扣減，兩個請求可能同時通過檢查。改成把檢查寫進 `UPDATE` 的條件：

```sql
UPDATE device_quota_daily SET reserved = reserved + 1
 WHERE device_id = @d AND quota_date = @t AND used + reserved + 1 <= call_limit
RETURNING call_limit - used - reserved;   -- 沒有回傳任何列 = 額度不足 → 429
```

PostgreSQL 更新同一列時會加列鎖，後到的請求會等前一個交易結束，再用更新後的值重新判斷條件。資料表另外加了 `CHECK (used + reserved <= call_limit)`，就算程式有錯，資料庫也不允許超用。

裝置次數、全站預算、圈存明細三件事放在同一個交易：預算不足時整筆回滾，剛才扣的裝置次數一起退回，不需要另外寫補償邏輯。

### 結算規則

| 結果 | 裝置次數 | 全站費用 | 回應 |
|---|---|---|---|
| 成功 | 扣 1 次 | 記實際費用 | 200 |
| AI 有回覆但內容不合規則 | 不扣（玩家沒拿到答案） | 記實際費用（費用已經發生） | 502 |
| 上游失敗（逾時、500、連不上） | 不扣 | 不記 | 502 |
| 玩家在等 AI 時斷線 | 照上面三列處理（AI 呼叫不會因斷線中斷） | 同左 | 記進冪等紀錄，同一個 key 重送直接拿到結果 |
| 呼叫 AI 前請求被取消、未預期例外 | 不扣 | 不記 | — |
| 裝置額度不足 | — | — | 429＋`Retry-After` |
| 全站預算不足 | 退回圈存 | — | 503 |

- 輸入 token 數在呼叫前用「字元數」當上限估計；上游沒回報用量時，用估計值計費。
- 呼叫 AI 時不傳入請求的取消訊號：上游可能已經開始產生內容、開始計費，中斷只會讓這筆費用沒記到帳。呼叫仍受 `Upstream:TimeoutSeconds` 限制。
- 金額一律 `decimal`／`numeric(12,6)`，無條件進位到小數 6 位。
- 「每日」以 UTC 日期計算（台灣時間早上 8 點換日），避免依賴容器時區。

### 程式在結算前當掉

每筆圈存在 `quota_reservations` 留一列，跟扣減在同一個交易建立。`MaintenanceService` 每 30 秒把超過 120 秒還沒結算的明細刪掉，並扣回對應的圈存量，用一句帶 CTE 的 SQL 完成。

如果卡住的請求後來才完成，結算時刪不到自己的明細，代表圈存已經被退回。這時只補記實際使用，不再扣圈存量；裝置次數只在不會超過上限時才補扣，避免違反 `CHECK`。整合測試 `Expired_reservation_is_released_and_late_settlement_still_balances` 驗證這條路徑。

## 2. 冪等

遊戲每次提問產生一個新的 `Idempotency-Key`，網路逾時重送時帶同一個 key。

| 情況 | 回應 |
|---|---|
| 第一次 | 正常執行；成功才記下回應 |
| 同一個 key，前一次已成功 | 回傳記下的回應，header 加 `Idempotent-Replayed: true`，不呼叫 AI、不扣額度 |
| 同一個 key，前一次還在處理 | 409 |
| 同一個 key，但請求內容不同 | 422 |
| 前一次失敗 | key 已釋放，可以用同一個 key 重試 |

- 用 `INSERT … ON CONFLICT DO NOTHING` 佔用 key，兩個相同 key 的請求同時到，只有一個能插入。
- key 的範圍是「裝置＋key」，不同裝置的 key 互不影響。
- 請求內容用 SHA-256 比對；回應與第一次一字不差（JSON 編碼器在 `Program.cs` 明確指定，回應與冪等紀錄共用）。
- 已完成的紀錄保留 24 小時，由背景清理刪除。

實作是 MVC 的 action filter（[`IdempotentAttribute.cs`](../src/MobiusGame.Api/Idempotency/IdempotentAttribute.cs)），掛在需要的 action 上，業務程式不用處理。

## 3. 熔斷

```mermaid
stateDiagram-v2
    [*] --> Closed
    Closed --> Open: 連續失敗 5 次
    Open --> HalfOpen: 30 秒後
    HalfOpen --> Closed: 試探成功
    HalfOpen --> Open: 試探失敗
```

- **Open**：直接回 503＋`Retry-After`，不圈存、不呼叫上游，`/health` 回報 `Degraded`。
- **HalfOpen**：只放一個請求去試探，其他請求照樣回 503。
- AI 有回覆但內容不合規則，算「上游正常」，不計入失敗。
- 放行後沒有拿到上游結果（例如額度不足、請求被取消）會歸還試探名額。少了這一步，請求在等待 AI 時被取消，熔斷器就永遠停在 HalfOpen。

**為什麼自己寫，不用 Polly**：需求是「連續失敗 N 次」；Polly 的熔斷器以一段時間內的失敗比例判斷，對應不直接。自己寫的版本 138 行，時鐘用 `TimeProvider` 注入，7 種狀態轉換都有單元測試（[`CircuitBreakerTests.cs`](../tests/MobiusGame.Api.Tests/CircuitBreakerTests.cs)）。熔斷之外不做自動重試：遊戲端在失敗時已經會改用離線對話。

## 4. 提示詞放在伺服器

如果遊戲送完整提示詞、代理只負責加上金鑰轉送，代理就成了任何人都能用的 AI 入口。所以遊戲只送結構化資料（哪個 NPC、玩家說了什麼、這個 NPC 可以說的事實），提示詞在伺服器組。

AI 的回覆再驗證一次（規則移植自原遊戲的 `response_validator.gd`）：

- `text` 不超過 600 字，NPC 回覆不能空白。
- 引用的事實（`cited_facts`）必須在允許清單內。
- NPC 回覆不能帶遊戲動作；調查回覆的動作類型要在白名單內。

不合規則一律回 502，遊戲改用離線對話。

**限制**：允許清單仍然是遊戲送來的，被修改過的遊戲可以塞假資料。影響只限於那個人自己的單機遊戲，不影響金鑰與費用。玩家輸入可能含提示注入，提示詞明確要求忽略，並限制輸出格式；這只能降低風險，無法保證完全擋住。

## 5. 裝置身分

- 註冊時產生 32 bytes 隨機 token（`mbx_` 開頭），只回傳一次，資料庫只存 SHA-256。token 是高熵隨機值，不需要 bcrypt 這類慢雜湊。
- 同一個 IP 每小時最多註冊 5 台。用 `pg_advisory_xact_lock` 讓同一個 IP 的註冊排隊，6 個註冊同時到也只會成功 2 個（整合測試設上限 2）。
- IP 只存加鹽雜湊。IPv4 只有約 43 億種，不加鹽可以窮舉還原。

## 6. 稽核 log

每個進到對話流程的請求寫一筆 `request_log`：

| 欄位 | 內容 |
|---|---|
| `result` | `ok`、`rejected`、`upstream_error`、`circuit_open`、`quota_exceeded`、`budget_exceeded`、`cancelled`、`error` |
| `reason` | 失敗原因（例如 `cited fact not allowed: F_X`、`upstream HTTP 500`） |
| `input_tokens`、`output_tokens`、`cost_usd`、`latency_ms` | 用量與耗時 |
| `player_says_length` | 玩家輸入的**字數**，不存原文 |

寫入失敗只記錯誤、不影響回應。費用的權威紀錄是 `budget_daily`，`request_log` 是明細與分析用。

## 資料表

| 資料表 | 用途 |
|---|---|
| `devices` | 裝置身分：`token_hash`、`status`（active／blocked）、加鹽的 IP 雜湊 |
| `device_quota_daily` | 每台裝置每日次數：`call_limit`、`reserved`、`used` |
| `budget_daily` | 全站每日費用：`limit_usd`、`reserved_usd`、`used_usd` |
| `quota_reservations` | 圈存明細；結算時刪除，逾時由背景清理退回 |
| `idempotency_keys` | 冪等紀錄，主鍵（裝置, key） |
| `request_log` | 稽核 log |

結構在 [`Data/Migrations/`](../src/MobiusGame.Api/Data/Migrations)。API 啟動時由 `DbMigrator` 依檔名順序執行，每個檔案一個交易，並用 advisory lock 避免多個執行個體同時跑 migration。

## 錯誤碼

| 狀態碼 | 情況 |
|---|---|
| 200 | 成功；`quota.remainingToday` 是這台裝置今天還剩幾次 |
| 400 | 欄位缺少或格式錯誤、玩家輸入超過 200 字、缺少 `Idempotency-Key` |
| 401 | 沒有 token、token 無效、裝置被封鎖 |
| 409 | 同一個 `Idempotency-Key` 的請求還在處理中 |
| 413 | body 超過 16 KB |
| 422 | 同一個 `Idempotency-Key` 用在不同的請求內容 |
| 429 | 裝置今天的額度用完（`Retry-After` 到下一個 UTC 午夜）；或同一個 IP 註冊太多台 |
| 502 | 上游失敗，或 AI 回覆不合規則；`detail` 寫原因 |
| 503 | 全站今天的預算用完；或熔斷中（`Retry-After` 到試探時間） |

錯誤內容採 RFC 9110 的 problem details 格式。上游的錯誤原文（例如金鑰無效）只寫進伺服器 log，不回傳給遊戲。

## 技術選擇

| 項目 | 選擇 | 理由 |
|---|---|---|
| 框架 | .NET 9 Web API（Controller） | 用 Controller 才能套用 `api/[controller]/[action]` 的路由慣例 |
| 資料存取 | Npgsql＋手寫 SQL | 核心邏輯幾乎都是帶條件的單句 `UPDATE` 與交易，SQL 直接寫出來，併發怎麼保證一看就知道；原本規劃 EF Core，實作時改掉 |
| 資料庫 | PostgreSQL 17 | 官方映像檔小、沒有授權問題；`RETURNING` 讓圈存的單句 SQL 好寫 |
| 熔斷 | 自寫 | 見第 3 節 |
| 測試 | xUnit＋Testcontainers | 併發測試要接真的資料庫才有意義 |
| 時鐘 | `TimeProvider` 注入 | 整合測試每個案例用不同的「今天」，每日額度與預算互不干擾；也能把時鐘往前調來測逾時 |

## 已知限制

- 熔斷狀態存在記憶體，多個執行個體各自判斷，重啟後歸零。
- 全站預算是單一資料列，所有請求的圈存在這一列上短暫排隊。流量大時要改成分片計數。
- `Pricing` 的 token 單價是示範值，`budget_daily` 記的是估算費用。
- 放在反向代理後面時，要設定 `TRUSTED_PROXY_NETWORKS`，註冊上限才會用玩家的 IP 計算；沒設定就不看 `X-Forwarded-For`，所有玩家共用代理的 IP。
- 輸入 token 數用字元數估計上限；實際用量若略高於估計值，當筆仍照實際費用記帳，可能讓當天費用略超過上限。
- 圈存逾時被退回後才回來的結算，照實記費用、不檢查預算上限（錢已經花了），並寫一筆 Warning log。啟動時檢查圈存時限至少比上游逾時多 30 秒，正常請求不會走到這裡。
- 冪等重送不寫稽核 log，因為沒有進到對話流程。
- 只在本機執行過。Android 要連代理，還需要開網路權限，並改用 HTTPS（Android 9 以上預設禁止明文 HTTP）。
