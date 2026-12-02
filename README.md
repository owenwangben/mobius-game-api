# mobius-game-api

Mobius 遊戲的 LLM 後端代理：遊戲只呼叫這支 API，AI 金鑰只存在伺服器端。

> 目前進度：M1（轉送）。NPC 對話與自由調查兩支 API 可用，提示詞在伺服器組、AI 回覆在伺服器驗證。
> 尚未做：裝置 token、每日額度（M2）。

## 架構

```
遊戲 ──▶ mobius-api ──▶ 上游 AI（預設 fake-llm；可換成 Anthropic / OpenAI 格式的服務）
              │
              └──▶ PostgreSQL（M2 起存裝置、額度、稽核 log）
```

一次對話的流程：驗證請求 → 在伺服器組提示詞 → 呼叫 AI → 解析回覆 → 驗證回覆（只能引用允許的事實、NPC 不能帶動作）→ 回傳。
任何一步失敗都回 502；遊戲收到非 200 會自動改用離線對話。

## API

路由比照 `api/[controller]/[action]`，業務 API 一律 `POST`。

| 路由 | 用途 |
|---|---|
| `POST api/Narrative/NpcTalk` | 跟 NPC 對話 |
| `POST api/Narrative/Investigate` | 自由調查（把玩家的話轉成最多一個遊戲動作） |
| `GET /health` | 健康檢查（含資料庫連線） |

| 狀態碼 | 情況 |
|---|---|
| 200 | 成功 |
| 400 | 欄位缺少或格式錯誤、玩家輸入超過 200 字 |
| 413 | body 超過 16 KB |
| 502 | 上游失敗（HTTP 錯誤、逾時、連不上）或 AI 回覆不合規則；`detail` 寫原因 |

範例請求見 [`src/MobiusGame.Api/MobiusGame.Api.http`](src/MobiusGame.Api/MobiusGame.Api.http)。

## 需求

- Docker Desktop（已啟動）
- 本機用 F5 執行或跑測試時才需要：.NET 9 SDK

## 用 Docker 執行（整套）

```powershell
Copy-Item .env.example .env   # 再把 POSTGRES_PASSWORD 改成自己的值
docker compose up -d --build
```

| 容器 | 本機 port | 說明 |
|---|---|---|
| `mobius-api` | 8080 | 代理本體 |
| `mobius-db` | 5432 | PostgreSQL 17 |
| `mobius-fake-llm` | 8081 | 假的 AI 服務 |

確認：

```powershell
Invoke-RestMethod http://localhost:8080/health          # 回傳 Healthy
docker exec -it mobius-db psql -U postgres -d mobius -c "select 1"
```

停止（資料保留在 volume `mobius-db-data`）：

```powershell
docker compose down
```

## 假的 AI 服務（fake-llm）

在玩家輸入裡加上 `[fake:情境]` 就能切換回覆，例如 `"你在哪？[fake:badfact]"`。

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

## 本機 F5 執行（只用 Docker 跑資料庫與 fake-llm）

```powershell
docker compose up -d db fake-llm
dotnet user-secrets --project src/MobiusGame.Api set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=mobius;Username=postgres;Password=<.env 裡的密碼>"
dotnet run --project src/MobiusGame.Api
```

瀏覽 `http://localhost:5080/health`。`appsettings.json` 預設的上游是 `http://localhost:8081/v1/messages`（fake-llm）。

## 測試

```powershell
dotnet test
```

- 單元測試：提示詞組裝、回覆解析、回覆驗證、上游呼叫（Anthropic／OpenAI 格式、逾時、錯誤）。
- 整合測試：用 `WebApplicationFactory` 跑完整管線（路由、模型驗證、錯誤格式），上游 AI 用假的取代。

## 來源說明

提示詞與回覆驗證規則移植自 Mobius 遊戲原專案的 `scripts/ai/llm_narrative.gd` 與 `scripts/ai/response_validator.gd`，提示詞原文照原樣保留。
