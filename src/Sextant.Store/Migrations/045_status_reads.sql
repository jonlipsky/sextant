-- Walk newest eligible publications first, stopping at the first matching branch job.
CREATE INDEX IF NOT EXISTS ix_snapshots_status_publication
ON snapshots(repository_id, published_at DESC)
WHERE status = 'complete' AND commit_id IS NOT NULL AND is_overlay = 0
  AND is_provider = 0 AND working_tree_delta IS NULL;

-- Seek to the latest terminal job for each candidate repository.
CREATE INDEX IF NOT EXISTS ix_snapshot_jobs_repository_latest
ON snapshot_jobs(repository_url, COALESCE(completed_at, updated_at) DESC, id DESC);
