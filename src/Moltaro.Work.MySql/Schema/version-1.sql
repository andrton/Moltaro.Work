-- Moltaro.Work schema version 1, MySQL 8.4 or later, InnoDB. Times are UTC.
-- The meaning of every table and column is in docs/storage.md. The tables are created in the connection's database,
-- its default schema; the store applies this script where it is missing, or the application applies it once, with its
-- own migration tool.
-- MySQL commits every CREATE TABLE at once, also inside a transaction, so a run that fails halfway leaves the tables it
-- created behind. Each table is created only where it is missing, and the version row is written last, after the last
-- table: so the version row proves the tables, and the script applied again completes what a run that failed halfway
-- left.

CREATE TABLE IF NOT EXISTS moltaro_work_schema (
    version int NOT NULL,
    CONSTRAINT moltaro_work_schema_pk PRIMARY KEY (version)
) ENGINE = InnoDB;

-- state: 1 waiting, 2 held, 3 finished, 4 dead.
-- MySQL has no partial index. The waiting, held, ended and scoped indexes begin with queue and then state, so that in the
-- ended one the finished and the dead items each have a range of their own, under the retention of their state; without
-- a partial index it is updated on every change of state. The scoped index holds the items of each scope in the order of
-- due_at and id: the claim of a scoped queue checks with one seek that no earlier due item of an item's scope waits. It
-- holds every row, so every enqueue and every change of an item's state updates it.
CREATE TABLE IF NOT EXISTS moltaro_work_item (
    id           bigint       NOT NULL AUTO_INCREMENT,
    queue        varchar(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    state        tinyint      NOT NULL,
    item_key     varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
    scope        varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
    payload      longtext     CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
    due_at       datetime(6)  NOT NULL,
    again_due_at datetime(6)  NULL,
    lease_until  datetime(6)  NULL,
    fence        bigint       NOT NULL DEFAULT 0,
    attempts     int          NOT NULL DEFAULT 0,
    enqueued_at  datetime(6)  NOT NULL,
    claimed_at   datetime(6)  NULL,
    finished_at  datetime(6)  NULL,
    reason       text         CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NULL,
    CONSTRAINT moltaro_work_item_pk PRIMARY KEY (id),
    CONSTRAINT moltaro_work_item_state CHECK (state BETWEEN 1 AND 4),
    CONSTRAINT moltaro_work_item_lease CHECK ((state = 2) = (lease_until IS NOT NULL)),
    CONSTRAINT moltaro_work_item_finished CHECK ((state >= 3) = (finished_at IS NOT NULL)),
    INDEX moltaro_work_item_waiting (queue, state, due_at, id),
    INDEX moltaro_work_item_held (queue, state, lease_until),
    INDEX moltaro_work_item_ended (queue, state, finished_at),
    INDEX moltaro_work_item_scoped (queue, state, scope, due_at, id)
) ENGINE = InnoDB;

-- A row exists exactly while an item holds its key: a coalescing item in every state, a log or run item while it waits
-- or is held. Its primary key is the one mechanism of one item per key. It is a table of its own, not a unique index of
-- the item table, because InnoDB checks a unique secondary index for a duplicate under next-key locks, which also lock
-- the entry after the key, and a primary key under a lock of the key's own record.
CREATE TABLE IF NOT EXISTS moltaro_work_active_key (
    queue    varchar(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    item_key varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NOT NULL,
    CONSTRAINT moltaro_work_active_key_pk PRIMARY KEY (queue, item_key)
) ENGINE = InnoDB;

-- A row exists exactly while moltaro_work_active_key has the key's row, and names the item that holds the key. It is a
-- table of its own, inserted after the item, so that an enqueue of a new key updates no row it inserted: an update makes
-- the lock of such a row explicit, and at REPEATABLE READ InnoDB copies an explicit lock as a gap lock when a page
-- splits.
CREATE TABLE IF NOT EXISTS moltaro_work_key_item (
    queue    varchar(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    item_key varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NOT NULL,
    item_id  bigint       NOT NULL,
    CONSTRAINT moltaro_work_key_item_pk PRIMARY KEY (queue, item_key)
) ENGINE = InnoDB;

-- A row exists exactly while an item of its scope is held: its primary key is the scope rule.
CREATE TABLE IF NOT EXISTS moltaro_work_scope (
    queue   varchar(100) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    scope   varchar(200) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_bin NOT NULL,
    item_id bigint       NOT NULL,
    CONSTRAINT moltaro_work_scope_pk PRIMARY KEY (queue, scope)
) ENGINE = InnoDB;

-- The version row, written last, so that it proves every table above.
INSERT INTO moltaro_work_schema (version) VALUES (1);
