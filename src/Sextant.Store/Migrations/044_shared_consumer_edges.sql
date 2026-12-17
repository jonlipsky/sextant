-- Each snapshot sharing a consumer version needs its own provider retention edge.
ALTER TABLE snapshot_dependencies RENAME TO old_snapshot_dependencies;
CREATE TABLE snapshot_dependencies (
    id INTEGER PRIMARY KEY,
    consumer_snapshot_id INTEGER NOT NULL,
    consumer_project_id INTEGER NOT NULL,
    provider_snapshot_id INTEGER NOT NULL,
    provider_project_id INTEGER NOT NULL,
    provider_repository_id INTEGER NOT NULL,
    provider_commit_sha TEXT NOT NULL,
    reference_kind TEXT NOT NULL,
    submodule_dirty INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    FOREIGN KEY (consumer_snapshot_id) REFERENCES snapshots(id) ON DELETE CASCADE,
    FOREIGN KEY (consumer_project_id) REFERENCES projects(id) ON DELETE CASCADE,
    FOREIGN KEY (provider_snapshot_id) REFERENCES snapshots(id) ON DELETE CASCADE,
    FOREIGN KEY (provider_project_id) REFERENCES projects(id) ON DELETE CASCADE,
    FOREIGN KEY (provider_repository_id) REFERENCES repositories(id) ON DELETE CASCADE,
    UNIQUE (consumer_project_id, provider_project_id, consumer_snapshot_id)
);
INSERT INTO snapshot_dependencies SELECT * FROM old_snapshot_dependencies;
DROP TABLE old_snapshot_dependencies;

-- Reverse lookup (usage query): given a provider project/snapshot, find its authorized consumers.
CREATE INDEX ix_snapdep_provider_project ON snapshot_dependencies(provider_project_id);
CREATE INDEX ix_snapdep_provider_snapshot ON snapshot_dependencies(provider_snapshot_id);
CREATE INDEX ix_snapdep_provider_repo ON snapshot_dependencies(provider_repository_id);
-- Forward lookup (a consumer snapshot's dependency set) + retention (which providers are still pinned).
CREATE INDEX ix_snapdep_consumer_snapshot ON snapshot_dependencies(consumer_snapshot_id);
CREATE INDEX ix_snapdep_consumer_project ON snapshot_dependencies(consumer_project_id);
