# mobius-game-api

Mobius 是一款第一人稱 3D 時間循環解謎遊戲，NPC 用大型語言模型（LLM）自由對話。這個 repo 是我替它寫的後端代理：遊戲不直接呼叫 AI 服務，改呼叫這支 API，金鑰只放在伺服器。

遊戲本體是改作別人的專案；這個 repo 的程式（API、資料庫結構、測試、Docker 設定）全部是我寫的。

## 為什麼要有這支代理

原遊戲把 AI 金鑰放在玩家電腦的環境變數裡，手機版則一律不用 AI，因為 APK 可以被解開，金鑰不能放進安裝檔。原作者在 README 寫明「手機連 LLM 的後端代理是期末項目，沒有做」。

代理補上這一塊，同時處理金鑰交出去之後一定會遇到的問題：誰在用、用了多少、AI 服務掛掉怎麼辦。我在金融業做後端，這些問題的處理方式跟帳務系統相同，所以用同一套做法：

| 問題 | 做法 | 在哪裡 |
|---|---|---|
| 同時有很多請求時，額度不能超扣 | 圈存→結算；用帶條件的單句 `UPDATE` 扣額度，資料表再加 `CHECK` 約束 | [`QuotaService.cs`](src/MobiusGame.Api/Billing/QuotaService.cs)、[`0001_*.sql`](src/MobiusGame.Api/Data/Migrations/0001_devices_quota_idempotency.sql) |
| 網路逾時重送，不能扣兩次 | `Idempotency-Key`：重送回傳原結果，處理中回 409，內容不同回 422 | [`Idempotency/`](src/MobiusGame.Api/Idempotency) |
| 程式在結算前當掉，額度不能一直卡住 | 圈存明細表＋背景清理逾時退回；晚到的結算改為只補記實際使用 | [`MaintenanceService.cs`](src/MobiusGame.Api/Maintenance/MaintenanceService.cs) |
| AI 服務一直失敗 | 熔斷器：連續失敗 5 次暫停 30 秒，之後只放一個請求試探 | [`CircuitBreaker.cs`](src/MobiusGame.Api/Upstream/CircuitBreaker.cs) |
| 代理不能變成誰都能用的免費 AI | 提示詞在伺服器組，遊戲只送結構化資料；AI 回覆再驗證一次 | [`Narrative/`](src/MobiusGame.Api/Narrative) |
| 事後要查得到 | 每個請求寫稽核 log（結果、token、費用、耗時），不存玩家輸入原文 | [`RequestLogStore.cs`](src/MobiusGame.Api/Audit/RequestLogStore.cs) |

每一項的設計細節與取捨寫在 [docs/architecture.md](docs/architecture.md)。

## 架構

```mermaid
flowchart LR
    game["Mobius 遊戲<br/>(Godot，Windows／Android)"]
    subgraph docker["docker compose"]
        api["mobius-api<br/>.NET 9 Web API"]
        db[("PostgreSQL 17")]
        fake["fake-llm<br/>假的 AI 服務"]
    end
    ai["AI 服務<br/>(Groq、Anthropic…)"]

    game -- "裝置 token＋Idempotency-Key" --> api
    api --> db
    api -- "預設" --> fake
    api -. "設定 .env 後" .-> ai
```

## 5 分鐘跑起來

需要 Docker。預設接 `fake-llm`，不需要任何 AI 金鑰。

```bash
git clone https://github.com/owenwangben/mobius-game-api.git
cd mobius-game-api
cp .env.example .env          # Windows PowerShell：Copy-Item .env.example .env
docker compose up -d --build
curl http://localhost:8080/health
```

`/health` 回 `Healthy` 就完成了。API 啟動時會自動建好資料表。

試一次 NPC 對話。請求內容在 [`scripts/demo-npc.json`](scripts/demo-npc.json)：玩家問警衛「你昨晚在哪？」，而警衛被設定要說謊。

bash：

```bash
TOKEN=$(curl -s -X POST localhost:8080/api/Auth/RegisterDevice | sed -E 's/.*"token":"([^"]+)".*/\1/')
curl -s -i -X POST localhost:8080/api/Narrative/NpcTalk \
  -H "Authorization: Bearer $TOKEN" -H "Idempotency-Key: demo-1" \
  -H "Content-Type: application/json" --data-binary @scripts/demo-npc.json
```

PowerShell：

```powershell
$token = (Invoke-RestMethod -Method Post http://localhost:8080/api/Auth/RegisterDevice).token
Invoke-WebRequest -Method Post http://localhost:8080/api/Narrative/NpcTalk `
  -Headers @{ Authorization = "Bearer $token"; "Idempotency-Key" = "demo-1" } `
  -ContentType "application/json; charset=utf-8" -InFile scripts/demo-npc.json
```

回應：`{"text":"[fake] 我整晚都在崗位上。","citedFacts":["F_GUARD_ROUTE"],"quota":{"remainingToday":29}}`。用同一個 `Idempotency-Key` 再送一次，會拿到一模一樣的內容，header 多了 `Idempotent-Replayed: true`，`remainingToday` 也不會減少。

請求內容放在檔案裡，是因為 Windows 的 Git Bash 會把命令列上的中文轉成系統編碼送出，伺服器收到的就不是 UTF-8。

更多情境（AI 回覆被擋、上游失敗、熔斷）在 [`MobiusGame.Api.http`](src/MobiusGame.Api/MobiusGame.Api.http)，Visual Studio 可以直接執行。

`.env.example` 的密碼與鹽是示範值，只在本機試用時可以不改。

### 不用原始碼：直接用 Docker Hub 映像檔

映像檔放在 Docker Hub：[`owen532/mobius-game-api`](https://hub.docker.com/r/owen532/mobius-game-api)、[`owen532/mobius-fake-llm`](https://hub.docker.com/r/owen532/mobius-fake-llm)。只要 [`deploy/`](deploy/) 裡的兩個檔案：

```powershell
# 把 deploy/docker-compose.yml 和 deploy/.env.example 放進同一個資料夾，在那個資料夾執行
Copy-Item .env.example .env      # 改掉 POSTGRES_PASSWORD 和 IP_HASH_SALT
docker compose up -d
Invoke-RestMethod http://localhost:8080/health
```

和上面的差別：映像檔用下載的，不在本機建置；資料庫和 fake-llm 不對外開埠，只開 api 的 8080。要接真的 AI，一樣在 `.env` 設定 `UPSTREAM_*`，金鑰用自己的。

## API

路由採 `api/[controller]/[action]`，業務 API 一律 `POST`。

| 路由 | 驗證 | 用途 |
|---|---|---|
| `POST api/Auth/RegisterDevice` | 不需要 | 註冊裝置、取得 token（只回傳這一次，伺服器只存雜湊） |
| `POST api/Narrative/NpcTalk` | `Authorization: Bearer mbx_…`＋`Idempotency-Key` | 跟 NPC 對話 |
| `POST api/Narrative/Investigate` | 同上 | 把玩家的話轉成最多一個遊戲動作 |
| `GET /health` | 不需要 | 資料庫連線＋熔斷狀態 |

任何非 200 的回應，遊戲都會改用離線對話，不會卡住。各狀態碼的意思見 [docs/architecture.md](docs/architecture.md#錯誤碼)。

## 測試

```bash
dotnet test     # 需要 .NET 9 SDK 與 Docker（整合測試用 Testcontainers 起一個真的 PostgreSQL）
```

79 個測試。併發與交易的行為用記憶體資料庫測不出來，所以整合測試都接真的 PostgreSQL。幾個關鍵案例：

- `Concurrent_requests_never_exceed_device_quota`：額度只剩 3 次時同時送 10 個請求，剛好 3 個成功、7 個回 429，資料庫的已用次數是 3、圈存是 0。
- `Expired_reservation_is_released_and_late_settlement_still_balances`：請求卡在 AI 呼叫時被背景清理退回圈存，之後請求完成，帳仍然平。
- `Circuit_opens_after_consecutive_upstream_failures`：上游連續失敗 3 次後，第 4 個請求直接回 503，沒有再呼叫上游。
- `Retry_with_same_key_replays_response_without_charging_again`：同一個 key 送兩次，AI 只被呼叫一次。
- `Client_disconnect_during_upstream_call_still_settles_and_replays`：玩家等 AI 時斷線，AI 呼叫照樣完成並記帳；同一個 key 重送直接拿到結果，AI 只被呼叫一次。

遊戲端另有 Godot 的 headless 測試，經過這支代理連到 `fake-llm` 時 411 項全過（遊戲 repo 的 `docs/14-backend-proxy.md`）。

## 技術

.NET 9 Web API、PostgreSQL 17、Npgsql（手寫 SQL 與 `.sql` migration）、xUnit＋Testcontainers、Docker Compose（多階段建置，以非 root 使用者執行）。

接真的 AI：在 `.env` 設定 `UPSTREAM_*`，支援 Anthropic 與 OpenAI 兩種格式。2026-12-03 用 Groq 免費額度的 `openai/gpt-oss-120b` 實測，回應約 0.8～1.6 秒。設定方式、`fake-llm` 的測試情境、防毒軟體攔截 HTTPS 時的處理，見 [docs/operations.md](docs/operations.md)。

## 已知限制

- 熔斷狀態存在記憶體，多個執行個體各自判斷。
- 全站預算是單一資料列，所有請求的圈存在這一列上短暫排隊。這個服務的流量沒問題，流量大時要改成分片計數。
- `Pricing` 的 token 單價是示範值，`budget_daily` 記的是估算費用。
- 只在本機執行過，沒有部署到雲端；Android 要連代理，還需要網路權限與 HTTPS，都還沒做。

完整清單見 [docs/architecture.md](docs/architecture.md#已知限制)。

## 來源與範圍

- 遊戲本體 Mobius 是他人作品的改作。
- 這個 repo 的提示詞與回覆驗證規則，移植自原遊戲的 `scripts/ai/llm_narrative.gd` 與 `scripts/ai/response_validator.gd`，提示詞原文保留不改；其餘程式都是新寫的。
- 遊戲端接上代理的改動（`ProxyNarrative`）在遊戲 repo，只動了 `scripts/ai/` 底下兩個檔案。
