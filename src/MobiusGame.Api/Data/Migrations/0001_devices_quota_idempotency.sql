-- M2：裝置身分、每日額度、全站預算、冪等
-- 「每日」以 UTC 日期計算（台灣時間早上 8 點換日）。

-- 裝置：只存 token 的 SHA-256，不存原文
CREATE TABLE devices (
    id              text        PRIMARY KEY,
    token_hash      char(64)    NOT NULL UNIQUE,
    status          text        NOT NULL DEFAULT 'active' CHECK (status IN ('active', 'blocked')),
    created_at      timestamptz NOT NULL,
    created_ip_hash char(64)    NOT NULL
);

CREATE INDEX ix_devices_ip_created ON devices (created_ip_hash, created_at);

-- 每台裝置每日呼叫次數：先圈存（reserved），成功後結算成已用（used）
CREATE TABLE device_quota_daily (
    device_id  text NOT NULL REFERENCES devices (id),
    quota_date date NOT NULL,
    call_limit int  NOT NULL CHECK (call_limit >= 0),
    reserved   int  NOT NULL DEFAULT 0 CHECK (reserved >= 0),
    used       int  NOT NULL DEFAULT 0 CHECK (used >= 0),
    PRIMARY KEY (device_id, quota_date),
    -- 第二道防線：就算程式有錯，資料庫也不允許超用
    CHECK (used + reserved <= call_limit)
);

-- 全站每日預算（美元）。圈存時用「最大可能費用」，結算時改成實際費用。
-- 實際輸入 token 可能略高於估計值，所以這裡不加 used + reserved <= limit 的 CHECK；
-- 超額只會發生在「已經圈存成功的那一筆」，之後的請求會被擋下。
CREATE TABLE budget_daily (
    budget_date  date          PRIMARY KEY,
    limit_usd    numeric(12,6) NOT NULL CHECK (limit_usd >= 0),
    reserved_usd numeric(12,6) NOT NULL DEFAULT 0 CHECK (reserved_usd >= 0),
    used_usd     numeric(12,6) NOT NULL DEFAULT 0 CHECK (used_usd >= 0)
);

-- 冪等：同一台裝置、同一個 Idempotency-Key 只會真的執行一次
CREATE TABLE idempotency_keys (
    device_id     text        NOT NULL REFERENCES devices (id),
    idem_key      text        NOT NULL,
    request_hash  char(64)    NOT NULL,
    status        text        NOT NULL CHECK (status IN ('processing', 'completed')),
    response_body text,
    created_at    timestamptz NOT NULL,
    PRIMARY KEY (device_id, idem_key)
);
