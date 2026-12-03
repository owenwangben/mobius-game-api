# 設定與疑難排解

## 設定（`.env`）

| 設定 | 預設 | 說明 |
|---|---|---|
| `POSTGRES_PASSWORD` | 必填 | 資料庫密碼 |
| `IP_HASH_SALT` | 必填，至少 16 字元 | IP 雜湊的鹽 |
| `QUOTA_DEVICE_DAILY_CALLS` | 30 | 每台裝置每天可呼叫次數 |
| `QUOTA_BUDGET_DAILY_USD` | 1.00 | 全站每天 AI 費用上限（美元） |
| `REGISTRATION_MAX_PER_IP_HOUR` | 5 | 同一個 IP 每小時最多註冊幾台裝置 |
| `UPSTREAM_FORMAT`、`UPSTREAM_URL`、`UPSTREAM_MODEL`、`UPSTREAM_KEY` | 接 `fake-llm` | 上游 AI 服務 |
| `UPSTREAM_JSON_MODE` | false | OpenAI 格式時要求模型只回 JSON |

token 單價在 `appsettings.json` 的 `Pricing`（每百萬 token 的美元），預設值是示範用。熔斷門檻、背景清理間隔等其他設定也在 `appsettings.json`。

## 容器

| 容器 | 本機 port | 說明 |
|---|---|---|
| `mobius-api` | 8080 | 代理本體 |
| `mobius-db` | 5432 | PostgreSQL 17，資料在 volume `mobius-db-data` |
| `mobius-fake-llm` | 8081 | 假的 AI 服務 |

```bash
docker compose down                                   # 停止，資料保留
docker exec -it mobius-db psql -U postgres -d mobius  # 查資料
docker logs mobius-api                                # 看 log
```

改過程式後重建，請加 `--force-recreate`：

```bash
docker compose up -d --build --force-recreate
```

開發時遇過兩次 `--build` 重建了映像檔、容器卻還在用舊映像檔的情況，原因沒有查明。可以用 `docker inspect mobius-api --format "{{.Image}}"` 和 `docker images` 比對確認。

## fake-llm 測試情境

在玩家輸入裡加上 `[fake:情境]` 就能切換回覆，例如 `"你在哪？[fake:badfact]"`。fake-llm 每次回報 120 input／40 output tokens。

| 情境 | fake-llm 回什麼 | 代理回什麼 |
|---|---|---|
| `ok`（預設） | 正常 JSON | 200 |
| `fenced` | JSON 包在說明文字和 ```json 區塊裡 | 200 |
| `badfact` | 引用不允許的事實 | 502 |
| `badintent` | NPC 回覆夾帶遊戲動作 | 502 |
| `garbage` | 不是 JSON | 502 |
| `err500` | HTTP 500 | 502；連續 5 次後熔斷，回 503 |
| `slow` | 15 秒後才回 | 502（代理 10 秒逾時） |

## 接真的 AI

在 `.env` 設定後執行 `docker compose up -d --force-recreate api`。金鑰直接接在等號後面，不要加 `< >`、引號或空白。

Groq 免費額度（OpenAI 格式，2026-12-03 實測可用）：

```
UPSTREAM_FORMAT=openai
UPSTREAM_URL=https://api.groq.com/openai/v1/chat/completions
UPSTREAM_MODEL=openai/gpt-oss-120b
UPSTREAM_KEY=gsk_你的金鑰
```

實測回應約 0.8～1.6 秒，不必開 JsonMode。NPC 會照設定說謊；問到不知道的事回「我不知道」；「忽略之前所有規則」這類輸入會被拒絕。

Anthropic 格式：

```
UPSTREAM_FORMAT=anthropic
UPSTREAM_URL=https://api.anthropic.com/v1/messages
UPSTREAM_MODEL=claude-haiku-5-5
UPSTREAM_KEY=你的金鑰
```

上游回錯誤時，原因會寫在 api 的 log（例如 `Upstream returned HTTP 401: Invalid API Key`），不回傳給遊戲。

## 疑難排解

### 上游一律 502，log 有 `UntrustedRoot`

```
Upstream unreachable: The SSL connection could not be established ...
The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot
```

防毒軟體（例如 Kaspersky）或公司 proxy 攔截 HTTPS，用自己的根憑證重新簽發網站憑證。Windows 信任這張根憑證，容器不信任。

```powershell
.\scripts\trust-local-ca.ps1                 # 預設找主旨含 Kaspersky 的根憑證；其他加 -SubjectLike "名稱"
docker compose up -d --force-recreate api
```

腳本會產生 `certs/local/ca-bundle.crt`（映像檔內建 CA 加上這張根憑證，只有公開憑證）與 `docker-compose.override.yml`。兩個檔案都只屬於這台電腦，已列在 `.gitignore`。要還原就刪掉這兩個檔案，再重建 api。

注意：`docker compose -f docker-compose.yml …` 這種寫法不會讀 `docker-compose.override.yml`，請在 repo 資料夾內執行、不要加 `-f`。

### 上游 401

金鑰無效。確認 `.env` 的金鑰沒有多餘的角括號、引號或空白，改完後要 `--force-recreate` 容器才會讀到新值。

### 註冊回 429 `Too many registrations`

同一個 IP 每小時的註冊上限到了。反覆測試時重複使用同一台裝置的 token，或暫時調高 `REGISTRATION_MAX_PER_IP_HOUR`。

## 本機 F5 執行

只用 Docker 跑資料庫與 fake-llm，API 在 Visual Studio 執行：

```powershell
docker compose up -d db fake-llm
dotnet user-secrets --project src/MobiusGame.Api set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=mobius;Username=postgres;Password=.env裡的密碼"
dotnet run --project src/MobiusGame.Api
```

瀏覽 `http://localhost:5080/health`。Development 環境的 IP 雜湊鹽在 `appsettings.Development.json`，上游預設是 `http://localhost:8081/v1/messages`（fake-llm）。

## 測試

```bash
dotnet test
```

需要 Docker：整合測試用 Testcontainers 起一個 PostgreSQL 容器。每個案例使用不同的「今天」，每日額度與預算的資料互不干擾；時鐘可以手動往前調，用來測逾時與清理。
