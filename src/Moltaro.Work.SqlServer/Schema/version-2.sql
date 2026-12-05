-- Moltaro.Work schema version 2, SQL Server 2019 or later: brings a schema of version 1 up to version 2.
-- The meaning of every table and column is in docs/storage.md. The table is created in the connection's default schema,
-- beside those of version 1; the store applies this script where the schema is older, in one transaction with the
-- steps before it, or the application applies it once, after the script of version 1, with its own migration tool.

-- A row stands for the pending report of a dead item. No foreign key, so that retention deletes the item alone, and the
-- table is created without a lock on moltaro_work_item.
CREATE TABLE moltaro_work_report (
    item_id bigint       NOT NULL,
    queue   varchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
    fence   bigint       NOT NULL,
    due_at  datetime2(6) NOT NULL,
    CONSTRAINT moltaro_work_report_pk PRIMARY KEY CLUSTERED (item_id)
);

CREATE INDEX moltaro_work_report_due ON moltaro_work_report (queue, due_at);

UPDATE moltaro_work_schema SET version = 2 WHERE version = 1;
