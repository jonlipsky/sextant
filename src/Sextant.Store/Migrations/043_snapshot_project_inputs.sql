-- Optional publication metadata. The source snapshot may expire independently.
CREATE TABLE IF NOT EXISTS snapshot_project_inputs (
    snapshot_id INTEGER NOT NULL,
    project_id INTEGER NOT NULL,
    fingerprint TEXT NOT NULL,
    reused_from_snapshot_id INTEGER,
    names_examined INTEGER NOT NULL,
    unbound_names INTEGER NOT NULL,
    unbound_invocations INTEGER NOT NULL,
    candidate_occurrences INTEGER NOT NULL,
    PRIMARY KEY (snapshot_id, project_id),
    FOREIGN KEY (snapshot_id, project_id) REFERENCES snapshot_projects(snapshot_id, project_id) ON DELETE CASCADE
);
