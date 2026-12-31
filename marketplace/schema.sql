CREATE TABLE IF NOT EXISTS wtf_identity (
    singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
    root TEXT NOT NULL, pin_key TEXT NOT NULL, provider TEXT NOT NULL
);

-- Private account/session records, author profiles, certificates, revocations,
-- reviews and reports are addressed by their exact kind and key.
CREATE TABLE IF NOT EXISTS wtf_records (
    kind TEXT NOT NULL, id TEXT NOT NULL, data TEXT NOT NULL,
    PRIMARY KEY (kind, id)
);

CREATE TABLE IF NOT EXISTS wtf_events (
    seq INTEGER PRIMARY KEY, at INTEGER NOT NULL,
    account TEXT NOT NULL, action TEXT NOT NULL, target TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS wtf_plugins (
    id TEXT PRIMARY KEY NOT NULL, author TEXT NOT NULL,
    description TEXT NOT NULL, readme TEXT NOT NULL,
    rating_sum INTEGER NOT NULL, rating_count INTEGER NOT NULL, archived INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS wtf_plugin_authors ON wtf_plugins(author, id);

-- The release JSON is immutable. Archiving only changes visibility.
CREATE TABLE IF NOT EXISTS wtf_releases (
    plugin TEXT NOT NULL, version TEXT NOT NULL, sort_version TEXT NOT NULL,
    api INTEGER NOT NULL, author_key TEXT NOT NULL, expires INTEGER NOT NULL,
    published INTEGER NOT NULL, archived INTEGER NOT NULL DEFAULT 0,
    upload TEXT NOT NULL UNIQUE, data TEXT NOT NULL,
    PRIMARY KEY (plugin, version)
);
CREATE INDEX IF NOT EXISTS wtf_versions ON wtf_releases(plugin, archived, sort_version DESC);

-- A random upload ID becomes reachable only in the final publish transaction.
CREATE TABLE IF NOT EXISTS wtf_chunks (
    upload TEXT NOT NULL, part INTEGER NOT NULL, created INTEGER NOT NULL,
    data BLOB NOT NULL, PRIMARY KEY (upload, part)
);
CREATE INDEX IF NOT EXISTS wtf_first_chunk ON wtf_chunks(created, upload) WHERE part=0;
