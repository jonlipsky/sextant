-- Issue #433: retain the request that replaced a coalesced branch intent.
ALTER TABLE branch_intents ADD COLUMN replaced_by_admission_id TEXT;
ALTER TABLE snapshot_jobs ADD COLUMN replaced_by_admission_id TEXT;
