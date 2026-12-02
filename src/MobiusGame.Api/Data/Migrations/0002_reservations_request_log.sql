-- M3：圈存明細（逾時自動解圈）、稽核 log

-- 每一筆圈存一列。結算或解圈時刪除；程式在結算前當掉時，
-- 背景清理會把超過時限的圈存退回（見 MaintenanceService）。
-- 不變式：device_quota_daily.reserved = 這台裝置當天的列數；
--         budget_daily.reserved_usd = 當天所有列的 max_cost_usd 總和。
CREATE TABLE quota_reservations (
    id           uuid          PRIMARY KEY,
    device_id    text          NOT NULL REFERENCES devices (id),
    quota_date   date          NOT NULL,
    max_cost_usd numeric(12,6) NOT NULL CHECK (max_cost_usd >= 0),
    created_at   timestamptz   NOT NULL
);

CREATE INDEX ix_quota_reservations_created ON quota_reservations (created_at);

-- M2 時期的圈存沒有明細可以對帳；正常情況下請求結束都會歸零，
-- 這裡把殘留值（程式曾在結算前中斷）清掉，讓上面的不變式從這版開始成立。
UPDATE device_quota_daily SET reserved = 0 WHERE reserved <> 0;
UPDATE budget_daily SET reserved_usd = 0 WHERE reserved_usd <> 0;

-- 稽核 log：每一次進到對話流程的請求寫一筆。
-- 不存玩家輸入原文，只存字數（隱私）。
CREATE TABLE request_log (
    id                 bigint        GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    created_at         timestamptz   NOT NULL,
    device_id          text          NOT NULL REFERENCES devices (id),
    endpoint           text          NOT NULL,
    npc_id             text,
    player_says_length int           NOT NULL,
    result             text          NOT NULL CHECK (result IN (
                           'ok', 'rejected', 'upstream_error', 'circuit_open',
                           'quota_exceeded', 'budget_exceeded', 'cancelled', 'error')),
    reason             text,
    input_tokens       int,
    output_tokens      int,
    cost_usd           numeric(12,6) NOT NULL DEFAULT 0,
    latency_ms         int           NOT NULL
);

CREATE INDEX ix_request_log_created ON request_log (created_at);
CREATE INDEX ix_request_log_device_created ON request_log (device_id, created_at);
