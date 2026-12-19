-- Only unarchived, expirable versions can trigger an archive warning.
-- The account policy moves the v2 capture cutoff without rewriting history.
CREATE INDEX archive_pending ON history(anchor)
  WHERE deleted_at=0 AND preserved=0 AND keep=0 AND anchor IS NOT NULL;
CREATE INDEX archive_pending_v1 ON history(max(expires, received))
  WHERE deleted_at=0 AND preserved=0 AND anchor IS NULL AND expires>0;
