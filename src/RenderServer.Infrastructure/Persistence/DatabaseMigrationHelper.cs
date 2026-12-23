using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace RenderServer.Infrastructure.Persistence;

/// <summary>
/// Safely migrates fresh databases, legacy databases created by EnsureCreatedAsync(),
/// and legacy databases left with an empty/incomplete __EFMigrationsHistory after a failed upgrade.
/// Uses SQLite's native BackupDatabase() API so committed WAL frames are included in the backup.
/// </summary>
public static class DatabaseMigrationHelper
{
    private const string InitialMigrationId = "20261218114500_InitialCreate";
    private const string ProductVersion = "10.0.16";

    private static readonly string[] ExpectedCoreTables =
    [
        "RenderJobs",
        "RenderTasks",
        "RenderAttempts",
        "JobArtifacts",
        "JobEvents"
    ];

    public static Task MigrateSafelyAsync(
        RenderServerDbContext db,
        ILogger logger,
        CancellationToken cancellationToken = default) =>
        MigrateSafelyAsync(db, logger, backupRetentionCount: 5, cancellationToken);

    public static async Task MigrateSafelyAsync(
        RenderServerDbContext db,
        ILogger logger,
        int backupRetentionCount,
        CancellationToken cancellationToken = default)
    {
        var conn = db.Database.GetDbConnection();
        var dbFilePath = conn.DataSource;
        var backupCreated = false;

        if (!string.IsNullOrWhiteSpace(dbFilePath) && dbFilePath != ":memory:" && File.Exists(dbFilePath))
        {
            await conn.OpenAsync(cancellationToken);
            try
            {
                var hasRenderJobs = await TableExistsAsync(conn, "RenderJobs", cancellationToken);
                var hasHistory = await TableExistsAsync(conn, "__EFMigrationsHistory", cancellationToken);
                var hasInitialMigration = hasHistory && await MigrationRecordExistsAsync(conn, InitialMigrationId, cancellationToken);

                // Detect BOTH untouched legacy EnsureCreated DBs AND legacy DBs where a prior MigrateAsync()
                // created an empty __EFMigrationsHistory table before failing on existing tables.
                if (hasRenderJobs && !hasInitialMigration)
                {
                    await VerifyLegacySchemaCompatibleAsync(conn, cancellationToken);

                    logger.LogWarning(
                        "Legacy-SQLite-Datenbank ohne eingetragene Initialmigration erkannt ({DbPath}, HistoryTabelle={HasHistory}). Erstelle konsistente SQLite-Sicherung und überführe Schema.",
                        dbFilePath,
                        hasHistory);

                    await CreateVerifiedSqliteBackupAsync(conn, dbFilePath, logger, backupRetentionCount, cancellationToken);
                    backupCreated = true;

                    await using var tx = await conn.BeginTransactionAsync(cancellationToken);

                    if (!await ColumnExistsAsync(conn, "RenderJobs", "ExpectedWidth", cancellationToken))
                    {
                        await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE \"RenderJobs\" ADD COLUMN \"ExpectedWidth\" INTEGER NULL;", cancellationToken);
                    }

                    if (!await ColumnExistsAsync(conn, "RenderJobs", "ExpectedHeight", cancellationToken))
                    {
                        await ExecuteNonQueryAsync(conn, tx, "ALTER TABLE \"RenderJobs\" ADD COLUMN \"ExpectedHeight\" INTEGER NULL;", cancellationToken);
                    }

                    await ExecuteNonQueryAsync(
                        conn,
                        tx,
                        """
                        CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                            "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                            "ProductVersion" TEXT NOT NULL
                        );
                        """,
                        cancellationToken);

                    await using (var insertCmd = conn.CreateCommand())
                    {
                        insertCmd.Transaction = tx;
                        insertCmd.CommandText = """
                            INSERT OR IGNORE INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
                            VALUES ($id, $ver);
                            """;
                        var pId = insertCmd.CreateParameter();
                        pId.ParameterName = "$id";
                        pId.Value = InitialMigrationId;
                        insertCmd.Parameters.Add(pId);

                        var pVer = insertCmd.CreateParameter();
                        pVer.ParameterName = "$ver";
                        pVer.Value = ProductVersion;
                        insertCmd.Parameters.Add(pVer);

                        await insertCmd.ExecuteNonQueryAsync(cancellationToken);
                    }

                    await tx.CommitAsync(cancellationToken);
                    logger.LogInformation("Legacy-Datenbank erfolgreich in EF-Migrationshistorie überführt.");
                }
            }
            finally
            {
                await conn.CloseAsync();
            }

            // Guarantee a verified WAL-consistent SQLite backup before ANY pending regular EF Core migration
            if (!backupCreated)
            {
                var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
                if (pending.Count > 0)
                {
                    await conn.OpenAsync(cancellationToken);
                    try
                    {
                        var hasAnyTable = await TableExistsAsync(conn, "RenderJobs", cancellationToken);
                        if (hasAnyTable)
                        {
                            logger.LogInformation(
                                "Ausstehende EF-Core-Migrationen erkannt ({Count}: {Migrations}). Erstelle vorab eine WAL-konsistente SQLite-Sicherung.",
                                pending.Count,
                                string.Join(", ", pending));

                            await CreateVerifiedSqliteBackupAsync(conn, dbFilePath, logger, backupRetentionCount, cancellationToken);
                        }
                    }
                    finally
                    {
                        await conn.CloseAsync();
                    }
                }
            }
        }

        await db.Database.MigrateAsync(cancellationToken);
    }

    private static async Task VerifyLegacySchemaCompatibleAsync(DbConnection conn, CancellationToken ct)
    {
        var existingTables = new List<string>();
        foreach (var table in ExpectedCoreTables)
        {
            if (await TableExistsAsync(conn, table, ct))
            {
                existingTables.Add(table);
            }
        }

        // At minimum RenderJobs must have its primary key column Id
        if (!await ColumnExistsAsync(conn, "RenderJobs", "Id", ct))
        {
            throw new InvalidOperationException(
                "Vorhandene Tabelle 'RenderJobs' entspricht nicht dem erwarteten RenderServer-Altschema (Spalte 'Id' fehlt).");
        }

        // If some core tables don't exist yet (e.g. minimal partial legacy DB), ensure they exist before marking InitialCreate applied
        if (existingTables.Count < ExpectedCoreTables.Length)
        {
            await EnsureMissingLegacyCoreTablesAsync(conn, ct);
        }
    }

    private static async Task EnsureMissingLegacyCoreTablesAsync(DbConnection conn, CancellationToken ct)
    {
        await using var tx = await conn.BeginTransactionAsync(ct);

        await ExecuteNonQueryAsync(conn, tx, """
            CREATE TABLE IF NOT EXISTS "JobEvents" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_JobEvents" PRIMARY KEY,
                "JobId" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                "Reason" TEXT NULL,
                CONSTRAINT "FK_JobEvents_RenderJobs_JobId" FOREIGN KEY ("JobId") REFERENCES "RenderJobs" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_JobEvents_JobId_CreatedAtUtc" ON "JobEvents" ("JobId", "CreatedAtUtc");
            """, ct);

        await ExecuteNonQueryAsync(conn, tx, """
            CREATE TABLE IF NOT EXISTS "RenderTasks" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_RenderTasks" PRIMARY KEY,
                "JobId" TEXT NOT NULL,
                "SequenceNumber" INTEGER NOT NULL,
                "FrameNumbersJson" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "ActiveAttemptId" TEXT NULL,
                "RetryCount" INTEGER NOT NULL,
                "CurrentFrame" INTEGER NULL,
                "ProgressPercent" REAL NOT NULL,
                "StartedAtUtc" TEXT NULL,
                "CompletedAtUtc" TEXT NULL,
                "ErrorMessage" TEXT NULL,
                CONSTRAINT "FK_RenderTasks_RenderJobs_JobId" FOREIGN KEY ("JobId") REFERENCES "RenderJobs" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_RenderTasks_JobId_SequenceNumber" ON "RenderTasks" ("JobId", "SequenceNumber");
            CREATE INDEX IF NOT EXISTS "IX_RenderTasks_Status" ON "RenderTasks" ("Status");
            CREATE INDEX IF NOT EXISTS "IX_RenderTasks_ActiveAttemptId" ON "RenderTasks" ("ActiveAttemptId");
            """, ct);

        await ExecuteNonQueryAsync(conn, tx, """
            CREATE TABLE IF NOT EXISTS "RenderAttempts" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_RenderAttempts" PRIMARY KEY,
                "TaskId" TEXT NOT NULL,
                "Status" TEXT NOT NULL,
                "BlenderVersion" TEXT NOT NULL,
                "DeviceInfoJson" TEXT NULL,
                "EffectiveSettingsJson" TEXT NULL,
                "LogFilePath" TEXT NOT NULL,
                "StartedAtUtc" TEXT NOT NULL,
                "LastProgressAtUtc" TEXT NULL,
                "EndedAtUtc" TEXT NULL,
                "ExitCode" INTEGER NULL,
                "ErrorMessage" TEXT NULL,
                CONSTRAINT "FK_RenderAttempts_RenderTasks_TaskId" FOREIGN KEY ("TaskId") REFERENCES "RenderTasks" ("Id") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS "IX_RenderAttempts_TaskId_StartedAtUtc" ON "RenderAttempts" ("TaskId", "StartedAtUtc");
            """, ct);

        await ExecuteNonQueryAsync(conn, tx, """
            CREATE TABLE IF NOT EXISTS "JobArtifacts" (
                "Id" TEXT NOT NULL CONSTRAINT "PK_JobArtifacts" PRIMARY KEY,
                "JobId" TEXT NOT NULL,
                "AttemptId" TEXT NOT NULL,
                "FrameNumber" INTEGER NOT NULL,
                "FileName" TEXT NOT NULL,
                "RelativePath" TEXT NOT NULL,
                "ContentType" TEXT NOT NULL,
                "SizeBytes" INTEGER NOT NULL,
                "Sha256" TEXT NOT NULL,
                "Width" INTEGER NOT NULL,
                "Height" INTEGER NOT NULL,
                "PreviewStatus" TEXT NOT NULL,
                "PreviewRelativePath" TEXT NULL,
                "PreviewError" TEXT NULL,
                "CreatedAtUtc" TEXT NOT NULL,
                CONSTRAINT "FK_JobArtifacts_RenderAttempts_AttemptId" FOREIGN KEY ("AttemptId") REFERENCES "RenderAttempts" ("Id") ON DELETE RESTRICT,
                CONSTRAINT "FK_JobArtifacts_RenderJobs_JobId" FOREIGN KEY ("JobId") REFERENCES "RenderJobs" ("Id") ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS "IX_JobArtifacts_JobId_FrameNumber" ON "JobArtifacts" ("JobId", "FrameNumber");
            CREATE INDEX IF NOT EXISTS "IX_JobArtifacts_AttemptId" ON "JobArtifacts" ("AttemptId");
            """, ct);

        await tx.CommitAsync(ct);
    }

    private static async Task CreateVerifiedSqliteBackupAsync(
        DbConnection sourceConn,
        string dbFilePath,
        ILogger logger,
        int retentionCount,
        CancellationToken ct)
    {
        if (sourceConn is not SqliteConnection sqliteSource)
        {
            throw new InvalidOperationException("Native SQLite-Sicherung erfordert eine SqliteConnection.");
        }

        var backupPath = $"{dbFilePath}.pre-migration-{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak";
        await using (var backupConn = new SqliteConnection($"Data Source={backupPath};Pooling=False"))
        {
            await backupConn.OpenAsync(ct);

            // Native SQLite online backup captures all committed WAL frames atomically
            sqliteSource.BackupDatabase(backupConn);

            await using var checkCmd = backupConn.CreateCommand();
            checkCmd.CommandText = "PRAGMA integrity_check;";
            var integrity = Convert.ToString(await checkCmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Integritätsprüfung der SQLite-Sicherung '{backupPath}' fehlgeschlagen: '{integrity}'.");
            }
        }

        logger.LogInformation("Konsistente SQLite-Sicherung (inkl. WAL) erstellt und geprüft: {BackupPath}", backupPath);
        RotateOldBackups(dbFilePath, retentionCount, logger);
    }

    private static void RotateOldBackups(string dbFilePath, int retentionCount, ILogger logger)
    {
        if (retentionCount < 1)
        {
            return;
        }

        try
        {
            var dir = Path.GetDirectoryName(dbFilePath);
            var fileName = Path.GetFileName(dbFilePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return;
            }

            var backups = Directory.GetFiles(dir, $"{fileName}.pre-migration-*.bak")
                .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                .Skip(retentionCount)
                .ToList();

            foreach (var old in backups)
            {
                try
                {
                    File.Delete(old);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Alte Migrationssicherung {BackupPath} konnte nicht gelöscht werden.", old);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Backup-Rotation fehlgeschlagen.");
        }
    }

    private static async Task<bool> TableExistsAsync(DbConnection conn, string tableName, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        var p = cmd.CreateParameter();
        p.ParameterName = "$name";
        p.Value = tableName;
        cmd.Parameters.Add(p);
        var result = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return result > 0;
    }

    private static async Task<bool> MigrationRecordExistsAsync(DbConnection conn, string migrationId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" = $id;";
        var p = cmd.CreateParameter();
        p.ParameterName = "$id";
        p.Value = migrationId;
        cmd.Parameters.Add(p);
        var result = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
        return result > 0;
    }

    private static async Task<bool> ColumnExistsAsync(DbConnection conn, string tableName, string columnName, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var name = reader.GetString(1);
            if (string.Equals(name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task ExecuteNonQueryAsync(DbConnection conn, DbTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
