-- Local history review fixes. Version 6.

-- The user declared the clip not a secret ("Not a secret" on a private clip,
-- or a rescue from the vault). The detector never flags it again, and agents
-- may read it when the user grants it.
ALTER TABLE clips ADD COLUMN declassified INTEGER NOT NULL DEFAULT 0;
