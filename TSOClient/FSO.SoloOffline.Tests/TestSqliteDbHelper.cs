using FSO.Server.Database;
using FSO.Server.Database.DA;
using Microsoft.Data.Sqlite;
using System;
using System.IO;

namespace FSO.SoloOffline.Tests
{
    /// <summary>
    /// Creates an isolated temporary SQLite database in %TEMP% matching the real
    /// Archive schema subsets used by SoloNpcSeeder and LotNpcManager.
    /// Never touches the user's real fsoarchive.db.
    /// </summary>
    public sealed class TestSqliteDbHelper : IDisposable
    {
        public string TempDir { get; }
        public string DbPath { get; }
        public string ConnectionString { get; }
        public IDAFactory DaFactory { get; }

        public TestSqliteDbHelper(string prefix = "fso_solo_db_")
        {
            TempDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(TempDir);
            DbPath = Path.Combine(TempDir, "test_archive.db");
            ConnectionString = $"Data Source={DbPath};Pooling=False";

            CreateSchema();

            DaFactory = new SqliteDAFactory(new DatabaseConfiguration
            {
                ConnectionString = ConnectionString,
                Engine = "sqlite"
            });
        }

        private void CreateSchema()
        {
            using var conn = new SqliteConnection(ConnectionString);
            conn.Open();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS fso_users (
                    user_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    username TEXT NOT NULL UNIQUE,
                    display_name TEXT,
                    email TEXT NOT NULL DEFAULT '',
                    user_state TEXT NOT NULL DEFAULT 'valid',
                    register_date INTEGER NOT NULL DEFAULT 0,
                    last_login INTEGER NOT NULL DEFAULT 0,
                    is_admin INTEGER NOT NULL DEFAULT 0,
                    is_moderator INTEGER NOT NULL DEFAULT 0,
                    is_banned INTEGER NOT NULL DEFAULT 0,
                    is_verified INTEGER NOT NULL DEFAULT 1,
                    shared_user INTEGER NOT NULL DEFAULT 0,
                    register_ip TEXT NOT NULL DEFAULT '127.0.0.1',
                    last_ip TEXT NOT NULL DEFAULT '127.0.0.1'
                );

                CREATE TABLE IF NOT EXISTS fso_avatars (
                    avatar_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    shard_id INTEGER NOT NULL DEFAULT 1,
                    user_id INTEGER NOT NULL,
                    name TEXT NOT NULL,
                    gender TEXT NOT NULL DEFAULT 'male',
                    date INTEGER NOT NULL DEFAULT 0,
                    skin_tone INTEGER NOT NULL DEFAULT 0,
                    head INTEGER NOT NULL DEFAULT 0,
                    body INTEGER NOT NULL DEFAULT 0,
                    body_swimwear INTEGER NOT NULL DEFAULT 2985002270733,
                    body_sleepwear INTEGER NOT NULL DEFAULT 2980707303437,
                    body_current INTEGER NOT NULL DEFAULT 0,
                    description TEXT NOT NULL DEFAULT '',
                    budget INTEGER NOT NULL DEFAULT 0,
                    privacy_mode INTEGER NOT NULL DEFAULT 0,
                    motive_data BLOB NOT NULL DEFAULT X'0000000000000000000000000000000000000000000000000000000000000000',
                    skilllock INTEGER NOT NULL DEFAULT 0,
                    lock_mechanical INTEGER NOT NULL DEFAULT 0,
                    lock_cooking INTEGER NOT NULL DEFAULT 0,
                    lock_charisma INTEGER NOT NULL DEFAULT 0,
                    lock_logic INTEGER NOT NULL DEFAULT 0,
                    lock_body INTEGER NOT NULL DEFAULT 0,
                    lock_creativity INTEGER NOT NULL DEFAULT 0,
                    skill_mechanical INTEGER NOT NULL DEFAULT 0,
                    skill_cooking INTEGER NOT NULL DEFAULT 0,
                    skill_charisma INTEGER NOT NULL DEFAULT 0,
                    skill_logic INTEGER NOT NULL DEFAULT 0,
                    skill_body INTEGER NOT NULL DEFAULT 0,
                    skill_creativity INTEGER NOT NULL DEFAULT 0,
                    current_job INTEGER NOT NULL DEFAULT 0,
                    is_ghost INTEGER NOT NULL DEFAULT 0,
                    ticker_death INTEGER NOT NULL DEFAULT 0,
                    ticker_gardener INTEGER NOT NULL DEFAULT 0,
                    ticker_maid INTEGER NOT NULL DEFAULT 0,
                    ticker_repairman INTEGER NOT NULL DEFAULT 0,
                    moderation_level INTEGER NOT NULL DEFAULT 0,
                    UNIQUE(shard_id, name)
                );

                CREATE TRIGGER IF NOT EXISTS fso_avatars_BEFORE_UPDATE
                BEFORE UPDATE ON fso_avatars
                BEGIN
                    SELECT CASE WHEN NEW.budget < 0 THEN
                        RAISE(ABORT, 'Transaction would cause avatar to have negative budget.')
                    END;
                END;

                CREATE TABLE IF NOT EXISTS fso_outfits (
                    outfit_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    avatar_owner INTEGER,
                    object_owner INTEGER,
                    asset_id INTEGER,
                    sale_price INTEGER NOT NULL DEFAULT 0,
                    purchase_price INTEGER NOT NULL DEFAULT 0,
                    outfit_type INTEGER NOT NULL DEFAULT 0,
                    outfit_source TEXT NOT NULL DEFAULT 'cas'
                );

                CREATE TABLE IF NOT EXISTS fso_lots (
                    lot_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    shard_id INTEGER NOT NULL DEFAULT 1,
                    name TEXT NOT NULL DEFAULT '',
                    description TEXT NOT NULL DEFAULT '',
                    owner_id INTEGER,
                    location INTEGER NOT NULL DEFAULT 0,
                    fake_location INTEGER NOT NULL DEFAULT 0,
                    neighborhood_id INTEGER NOT NULL DEFAULT 1,
                    created_date INTEGER NOT NULL DEFAULT 0,
                    category_change_date INTEGER NOT NULL DEFAULT 0,
                    category TEXT NOT NULL DEFAULT 'skills',
                    buildable_area INTEGER NOT NULL DEFAULT 0,
                    ring_backup_num INTEGER NOT NULL DEFAULT 1,
                    admit_mode INTEGER NOT NULL DEFAULT 0,
                    move_flags INTEGER NOT NULL DEFAULT 0,
                    skill_mode INTEGER NOT NULL DEFAULT 0,
                    archive_flags INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS fso_roommates (
                    avatar_id INTEGER NOT NULL,
                    lot_id INTEGER NOT NULL,
                    permissions_level INTEGER NOT NULL DEFAULT 0,
                    is_pending INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (avatar_id, lot_id)
                );

                CREATE TABLE IF NOT EXISTS fso_avatar_claims (
                    avatar_claim_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    avatar_id INTEGER NOT NULL UNIQUE,
                    owner TEXT NOT NULL DEFAULT '',
                    location INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS fso_relationships (
                    from_id INTEGER NOT NULL,
                    to_id INTEGER NOT NULL,
                    value INTEGER NOT NULL DEFAULT 0,
                    "index" INTEGER NOT NULL DEFAULT 0,
                    comment_id INTEGER,
                    date INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (from_id, to_id, "index")
                );

                CREATE TABLE IF NOT EXISTS fso_joblevels (
                    avatar_id INTEGER NOT NULL,
                    job_type INTEGER NOT NULL DEFAULT 0,
                    job_experience INTEGER NOT NULL DEFAULT 0,
                    job_level INTEGER NOT NULL DEFAULT 0,
                    job_sickdays INTEGER NOT NULL DEFAULT 0,
                    job_statusflags INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (avatar_id, job_type)
                );

                CREATE TABLE IF NOT EXISTS fso_bookmarks (
                    avatar_id INTEGER NOT NULL,
                    type INTEGER NOT NULL DEFAULT 0,
                    target_id INTEGER NOT NULL,
                    PRIMARY KEY (avatar_id, type, target_id)
                );

                CREATE TABLE IF NOT EXISTS fso_lot_admit (
                    lot_id INTEGER NOT NULL,
                    avatar_id INTEGER NOT NULL,
                    admit_type INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (avatar_id, lot_id)
                );

                INSERT INTO fso_users (user_id, username, display_name, email, user_state, register_date, is_admin, is_moderator, is_banned, is_verified, shared_user)
                VALUES (1, 'archive_shared', 'Archive Shared', 'shared@solo.local', 'valid', 1000, 0, 0, 0, 1, 1);
                """;
            cmd.ExecuteNonQuery();
        }

        public void Execute(string sql, params (string name, object value)[] parameters)
        {
            using var conn = new SqliteConnection(ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
            cmd.ExecuteNonQuery();
        }

        public T Scalar<T>(string sql, params (string name, object value)[] parameters)
        {
            using var conn = new SqliteConnection(ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters)
            {
                cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }
            object val = cmd.ExecuteScalar();
            return (T)Convert.ChangeType(val, typeof(T));
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(TempDir))
                    Directory.Delete(TempDir, true);
            }
            catch
            {
                // Best-effort cleanup of isolated %TEMP% directory.
            }
        }
    }
}
