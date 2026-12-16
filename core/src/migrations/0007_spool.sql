-- Byte count includes the nonce and authentication tag. Zero means the
-- attachment lives in the configured folder, or the clip has none.
ALTER TABLE clips ADD COLUMN spooled INTEGER NOT NULL DEFAULT 0;
ALTER TABLE clips ADD COLUMN spool_after INTEGER NOT NULL DEFAULT 0;
CREATE INDEX spool_due ON clips(spool_after) WHERE spooled>0;
-- Deleted items still awaiting cleanup also consume the spool budget.
ALTER TABLE garbage ADD COLUMN spooled INTEGER NOT NULL DEFAULT 0;
-- A creation intent can only own an empty file until exclusive creation
-- has been acknowledged. Never collect a foreign file that won the race.
ALTER TABLE garbage ADD COLUMN creating INTEGER NOT NULL DEFAULT 0;
