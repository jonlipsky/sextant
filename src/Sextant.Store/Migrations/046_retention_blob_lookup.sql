-- #504. Match SourceTextStore.SweepKey without rebuilding a set of all file versions.
CREATE INDEX IF NOT EXISTS ix_file_versions_sweep_key ON file_versions(substr(content_hash, 1, 16));
