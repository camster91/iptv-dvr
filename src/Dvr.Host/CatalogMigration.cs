namespace Dvr.Host;

internal static class CatalogMigration
{
    internal const long Version = 3;

    // Called before any existing DDL, including legacy migration attempts.
    internal static void CheckCompatibility(NativeSqlite db)
    {
        if (db.Scalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='catalog_schema'") == 0) return;
        var version = db.Scalar<long>("SELECT version FROM catalog_schema WHERE id=1");
        if (version > Version) throw new InvalidOperationException("catalog-schema-too-new");
        if (version < 0) throw new InvalidOperationException("catalog-schema-invalid");
    }

    internal static void Apply(NativeSqlite db)
    {
        CheckCompatibility(db);
        db.Transaction(() =>
        {
            db.Execute("CREATE TABLE IF NOT EXISTS catalog_schema(id INTEGER PRIMARY KEY CHECK(id=1),version INTEGER NOT NULL)");
            var version = db.Scalar<long>("SELECT version FROM catalog_schema WHERE id=1");
            db.Execute("CREATE INDEX IF NOT EXISTS programme_projection_window ON programmes(start_ms,end_ms,title,channel_id)");
            if (version is not (0 or 2 or 3)) throw new InvalidOperationException("catalog-schema-unsupported");
            if (version == 0)
            {
            Add(db, "sources", "catalog_generation", "INTEGER NOT NULL DEFAULT 0");
            var addedState = Add(db, "channels", "catalog_state", "TEXT NOT NULL DEFAULT 'active'");
            Add(db, "channels", "last_seen_generation", "INTEGER NOT NULL DEFAULT 0");
            Add(db, "channels", "identity_version", "INTEGER NOT NULL DEFAULT 0");
            Add(db, "programmes", "airing_id", "TEXT");
            Add(db, "programmes", "projection_state", "TEXT NOT NULL DEFAULT 'current'");
            Add(db, "programmes", "projection_origin", "TEXT NOT NULL DEFAULT 'legacy'");
            if (addedState) db.Execute("UPDATE channels SET catalog_state='legacy-unresolved'");
            db.Execute("""
                CREATE TABLE IF NOT EXISTS feed_identity_aliases(source_id TEXT NOT NULL,identity_kind TEXT NOT NULL,identity_digest TEXT NOT NULL,channel_id TEXT NOT NULL,PRIMARY KEY(source_id,identity_kind,identity_digest));
                CREATE INDEX IF NOT EXISTS feed_alias_channel ON feed_identity_aliases(channel_id);
                CREATE TABLE IF NOT EXISTS feed_presentations(id TEXT PRIMARY KEY,source_id TEXT NOT NULL,channel_id TEXT NOT NULL,name TEXT NOT NULL,guide_key TEXT,group_title TEXT,language TEXT,advertised_quality TEXT,presentation_key TEXT NOT NULL,generation INTEGER NOT NULL,UNIQUE(channel_id,presentation_key));
                CREATE INDEX IF NOT EXISTS feed_presentations_source ON feed_presentations(source_id,generation);
                CREATE INDEX IF NOT EXISTS channels_catalog_guide ON channels(source_id,guide_key,catalog_state);
                CREATE TABLE IF NOT EXISTS source_guides(id TEXT PRIMARY KEY,source_id TEXT NOT NULL,guide_key TEXT NOT NULL,generation INTEGER NOT NULL,last_success_ms INTEGER NOT NULL,anchor_channel_id TEXT,UNIQUE(source_id,guide_key));
                CREATE TABLE IF NOT EXISTS guide_airings(id TEXT PRIMARY KEY,guide_id TEXT NOT NULL,title TEXT NOT NULL,start_ms INTEGER NOT NULL,end_ms INTEGER NOT NULL,episode_key TEXT,identity TEXT NOT NULL,category TEXT NOT NULL,metadata_fingerprint TEXT NOT NULL,generation INTEGER NOT NULL,current INTEGER NOT NULL,UNIQUE(guide_id,start_ms,end_ms,metadata_fingerprint));
                CREATE INDEX IF NOT EXISTS guide_airings_guide_time ON guide_airings(guide_id,current,start_ms,end_ms);
                CREATE INDEX IF NOT EXISTS guide_airings_title_time ON guide_airings(title,start_ms);
                CREATE INDEX IF NOT EXISTS programmes_airing ON programmes(airing_id);
                CREATE INDEX IF NOT EXISTS series_claim_programme ON series_episode_claims(programme_id);
                """);
            if (db.Scalar<long>("SELECT COUNT(*) FROM (SELECT airing_id,channel_id FROM programmes WHERE airing_id IS NOT NULL GROUP BY airing_id,channel_id HAVING COUNT(*)>1)") != 0)
                throw new InvalidOperationException("guide-projection-ambiguous");
            db.Execute("CREATE UNIQUE INDEX IF NOT EXISTS programme_airing_channel ON programmes(airing_id,channel_id) WHERE airing_id IS NOT NULL");
            }
            db.Execute("""
                CREATE TABLE IF NOT EXISTS recording_intents(
                    user_id TEXT NOT NULL,
                    client_key TEXT NOT NULL,
                    body_digest TEXT NOT NULL,
                    state TEXT NOT NULL CHECK(state IN ('committed','refused')),
                    job_id TEXT,
                    programme_id TEXT,
                    channel_id TEXT NOT NULL,
                    result_code TEXT NOT NULL,
                    created_ms INTEGER NOT NULL,
                    saved_status INTEGER NOT NULL CHECK(saved_status BETWEEN 200 AND 599),
                    saved_payload TEXT NOT NULL,
                    PRIMARY KEY(user_id,client_key),
                    CHECK(state<>'committed' OR (job_id IS NOT NULL AND programme_id IS NOT NULL))
                );
                """);
            Add(db, "guide_airings", "subtitle", "TEXT");
            Add(db, "guide_airings", "description", "TEXT");
            Add(db, "guide_airings", "season_number", "INTEGER");
            Add(db, "guide_airings", "episode_number", "INTEGER");
            Add(db, "guide_airings", "original_air_date", "TEXT");
            Add(db, "guide_airings", "is_new", "INTEGER");
            Add(db, "guide_airings", "is_repeat", "INTEGER");
            db.Execute("INSERT INTO catalog_schema(id,version) VALUES(1,?) ON CONFLICT(id) DO UPDATE SET version=excluded.version", Version);
        });
    }

    private static bool Add(NativeSqlite db, string table, string column, string declaration)
    {
        if (db.Query("PRAGMA table_info(" + table + ")").Any(x => string.Equals(x["name"] as string, column, StringComparison.Ordinal))) return false;
        db.Execute("ALTER TABLE " + table + " ADD COLUMN " + column + " " + declaration);
        return true;
    }
}
