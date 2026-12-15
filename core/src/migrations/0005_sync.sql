-- Sync review fixes. Version 5.

-- Clips withdrawn from the relay while this device keeps them (made private).
-- nonce is that of the signed deletion this device sent: its own echo leaves
-- the local copy alone, any other deletion of the ID still removes it.
CREATE TABLE withdrawals(id TEXT PRIMARY KEY, nonce TEXT NOT NULL);
