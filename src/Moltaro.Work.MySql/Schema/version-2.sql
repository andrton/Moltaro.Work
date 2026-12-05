-- Moltaro.Work schema version 2, MySQL 8.4 or later, InnoDB: brings a schema of version 1 up to version 2.
-- The meaning of every table and column is in docs/storage.md. The table is created in the connection's database,
-- beside those of version 1; the store applies this script where the schema is older, or the application applies it
-- once, after the script of version 1, with its own migration tool.
-- MySQL commits a CREATE TABLE at once, so a run that fails halfway leaves the table behind. The table is created only
-- where it is missing, and the version is written last, after the table: so version 2 proves the table, and the script
-- applied again completes what a run that failed halfway left.

-- A row stands for the pending report of a dead item. No foreign key, so that retention deletes the item alone, and the
-- table is created without a lock on moltaro_work_item.
CREATE TABLE IF NOT EXISTS moltaro_work_report (
    item_id bigint       NOT NULL,
    queue   varchar(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    fence   bigint       NOT NULL,
    due_at  datetime(6)  NOT NULL,
    CONSTRAINT moltaro_work_report_pk PRIMARY KEY (item_id),
    INDEX moltaro_work_report_due (queue, due_at)
) ENGINE = InnoDB;

-- The version write, last: it inserts the row 2 where it is missing and deletes the row 1, also one that a concurrent
-- run of the script of version 1 inserted meanwhile. Either statement may run again.
INSERT IGNORE INTO moltaro_work_schema (version) VALUES (2);
DELETE FROM moltaro_work_schema WHERE version = 1;
