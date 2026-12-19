-- Replace the expiry and capture indexes with deadlines grouped by receipt
-- state. The warning only reads pending versions. Cleanup reads both groups.
CREATE INDEX expiry_v1 ON history(preserved, max(expires, received))
  WHERE deleted_at=0 AND anchor IS NULL AND expires>0;

-- The shortest enabled retention is one day. For ordinary captures the
-- capture day alone determines the deadline. Late arrivals and unpins may
-- have a later floor, so seek those separately by that floor.
CREATE INDEX expiry_capture ON history(preserved, anchor)
  WHERE deleted_at=0 AND keep=0 AND anchor IS NOT NULL AND max(grace, received)<=anchor+86400;
CREATE INDEX expiry_delayed ON history(preserved, max(grace, received))
  WHERE deleted_at=0 AND keep=0 AND anchor IS NOT NULL AND max(grace, received)>anchor+86400;

DROP INDEX due;
DROP INDEX live_anchor;
