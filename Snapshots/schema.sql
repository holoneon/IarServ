-- Apply once to the dedicated kittycat_queue database as an administrator.
-- Tables hold indexes only. The durable manifests and blobs live in B2.
CREATE TABLE IF NOT EXISTS kittycat_blobs_v1 (
    repository CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    sha256 CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    bytes BIGINT UNSIGNED NOT NULL,
    codec VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'raw',
    stored_bytes BIGINT UNSIGNED NULL,
    PRIMARY KEY (repository, sha256)
) ENGINE=InnoDB;

-- Safe for databases created during the previous draft: old blobs remain raw.
ALTER TABLE kittycat_blobs_v1
    ADD COLUMN IF NOT EXISTS codec VARCHAR(8) CHARACTER SET ascii COLLATE ascii_bin NOT NULL DEFAULT 'raw',
    ADD COLUMN IF NOT EXISTS stored_bytes BIGINT UNSIGNED NULL;

CREATE TABLE IF NOT EXISTS kittycat_grid_assets_v1 (
    repository CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    grid_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    asset_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    record_json LONGTEXT NOT NULL,
    PRIMARY KEY (repository, grid_id, asset_id)
) ENGINE=InnoDB;

CREATE TABLE IF NOT EXISTS kittycat_snapshots_v1 (
    repository CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    grid_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    avatar_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    snapshot_id CHAR(36) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    created_utc DATETIME(6) NOT NULL,
    fingerprint CHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    object_key VARCHAR(512) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
    asset_count INT UNSIGNED NOT NULL,
    missing_count INT UNSIGNED NOT NULL,
    PRIMARY KEY (repository, grid_id, avatar_id, snapshot_id),
    KEY latest (repository, grid_id, avatar_id, created_utc)
) ENGINE=InnoDB;
