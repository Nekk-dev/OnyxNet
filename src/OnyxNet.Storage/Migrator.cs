using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace OnyxNet.Storage;

/// <summary>Forward-only migrations tracked with PRAGMA user_version. Each migration runs in one transaction.</summary>
internal static class Migrator
{
    // Index 0 = migration to version 1, and so on. Never edit a shipped migration; append a new one.
    private static readonly string[] Migrations =
    [
        """
        CREATE TABLE Processes (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Name TEXT NOT NULL,
            ExecutablePath TEXT,
            SignatureStatus TEXT,
            FirstSeen TEXT NOT NULL,
            LastSeen TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IX_Processes_Name_Path ON Processes(Name, IFNULL(ExecutablePath, ''));

        CREATE TABLE Connections (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProcessId INTEGER REFERENCES Processes(Id) ON DELETE SET NULL,
            Pid INTEGER NOT NULL,
            Protocol TEXT NOT NULL,
            LocalAddress TEXT NOT NULL,
            LocalPort INTEGER NOT NULL,
            RemoteAddress TEXT,
            RemotePort INTEGER,
            State TEXT,
            FirstSeen TEXT NOT NULL,
            LastSeen TEXT NOT NULL
        );
        CREATE INDEX IX_Connections_LastSeen ON Connections(LastSeen);
        CREATE INDEX IX_Connections_Remote ON Connections(RemoteAddress, RemotePort);
        CREATE INDEX IX_Connections_Process ON Connections(ProcessId);

        CREATE TABLE Devices (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            MacAddress TEXT,
            IpAddress TEXT NOT NULL,
            Hostname TEXT,
            Vendor TEXT,
            DeviceType TEXT,
            IsTrusted INTEGER NOT NULL DEFAULT 0,
            FirstSeen TEXT NOT NULL,
            LastSeen TEXT NOT NULL
        );
        CREATE INDEX IX_Devices_Mac ON Devices(MacAddress);
        CREATE INDEX IX_Devices_Ip ON Devices(IpAddress);

        CREATE TABLE Ports (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProcessId INTEGER REFERENCES Processes(Id) ON DELETE SET NULL,
            Protocol TEXT NOT NULL,
            LocalAddress TEXT NOT NULL,
            Port INTEGER NOT NULL,
            FirstSeen TEXT NOT NULL,
            LastSeen TEXT NOT NULL
        );
        CREATE INDEX IX_Ports_Port ON Ports(Protocol, Port);

        CREATE TABLE SecurityAlerts (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Timestamp TEXT NOT NULL,
            Category TEXT NOT NULL,
            RiskLevel TEXT NOT NULL,
            ProcessName TEXT,
            Pid INTEGER,
            RemoteAddress TEXT,
            RemotePort INTEGER,
            Protocol TEXT,
            Reason TEXT NOT NULL,
            RecommendedAction TEXT,
            Status TEXT NOT NULL DEFAULT 'New'
        );
        CREATE INDEX IX_SecurityAlerts_Timestamp ON SecurityAlerts(Timestamp);
        CREATE INDEX IX_SecurityAlerts_Status ON SecurityAlerts(Status, RiskLevel);

        CREATE TABLE TrustedItems (
            Kind TEXT NOT NULL,
            Key TEXT NOT NULL,
            Note TEXT,
            AddedAt TEXT NOT NULL,
            PRIMARY KEY (Kind, Key)
        );

        CREATE TABLE TrafficStats (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BucketStart TEXT NOT NULL,
            Scope TEXT NOT NULL,
            ScopeKey TEXT NOT NULL,
            BytesDown INTEGER NOT NULL,
            BytesUp INTEGER NOT NULL,
            Accuracy TEXT NOT NULL
        );
        CREATE INDEX IX_TrafficStats_Bucket ON TrafficStats(BucketStart, Scope, ScopeKey);

        CREATE TABLE NetworkAdapters (
            Id TEXT PRIMARY KEY,
            Name TEXT NOT NULL,
            Description TEXT,
            MacAddress TEXT,
            Type TEXT,
            FirstSeen TEXT NOT NULL,
            LastSeen TEXT NOT NULL
        );

        CREATE TABLE GameSessions (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            GameName TEXT NOT NULL,
            ExecutablePath TEXT,
            StartedAt TEXT NOT NULL,
            EndedAt TEXT,
            EndpointCount INTEGER NOT NULL DEFAULT 0,
            BytesUp INTEGER,
            BytesDown INTEGER
        );
        CREATE INDEX IX_GameSessions_Started ON GameSessions(StartedAt);

        CREATE TABLE AppSettings (
            Key TEXT PRIMARY KEY,
            Value TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL
        );
        """,
        """
        CREATE UNIQUE INDEX UX_Devices_MacAddress ON Devices(MacAddress) WHERE MacAddress IS NOT NULL;
        """,
        """
        DROP INDEX IF EXISTS IX_TrafficStats_Bucket;
        CREATE UNIQUE INDEX UX_TrafficStats_Bucket ON TrafficStats(BucketStart, Scope, ScopeKey);
        """,
        """
        ALTER TABLE SecurityAlerts ADD COLUMN AlertKey TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN RuleId TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN Title TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN Evidence TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN LastSeen TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN ExecutablePath TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN ConnectionKey TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN DeviceKey TEXT;
        ALTER TABLE SecurityAlerts ADD COLUMN TrustKey TEXT;
        CREATE UNIQUE INDEX UX_SecurityAlerts_Key ON SecurityAlerts(AlertKey) WHERE AlertKey IS NOT NULL;
        """,
        """
        ALTER TABLE GameSessions ADD COLUMN TcpEndpoints INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE GameSessions ADD COLUMN UdpEndpoints INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE GameSessions ADD COLUMN PossibleP2PEndpoints INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE GameSessions ADD COLUMN HasByteCounts INTEGER NOT NULL DEFAULT 0;
        CREATE TABLE GameSessionEndpoints (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            SessionId INTEGER NOT NULL REFERENCES GameSessions(Id) ON DELETE CASCADE,
            Protocol TEXT NOT NULL,
            RemoteAddress TEXT NOT NULL,
            RemotePort INTEGER NOT NULL,
            FirstSeen TEXT NOT NULL,
            LastSeen TEXT NOT NULL,
            BytesDown INTEGER NOT NULL,
            BytesUp INTEGER NOT NULL,
            Classification TEXT NOT NULL,
            Confidence INTEGER NOT NULL
        );
        CREATE INDEX IX_GameSessionEndpoints_Session ON GameSessionEndpoints(SessionId);
        """,
    ];

    public static int Apply(SqliteConnection conn, ILogger log)
    {
        var current = GetVersion(conn);
        for (var v = current; v < Migrations.Length; v++)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = Migrations[v];
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"PRAGMA user_version = {v + 1};";
            cmd.ExecuteNonQuery();
            tx.Commit();
            log.LogInformation("Database migrated to version {Version}", v + 1);
        }
        return Migrations.Length;
    }

    private static int GetVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
}
