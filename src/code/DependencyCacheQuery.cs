// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Microsoft.PowerShell.PSResourceGet.UtilClasses;
using NuGet.Versioning;

namespace Microsoft.PowerShell.PSResourceGet.Cmdlets
{
    /// <summary>
    /// A cached PowerShell Gallery package version: its version string and the Gallery's raw V2 Atom entry.
    /// </summary>
    internal sealed class DependencyCacheEntry
    {
        public DependencyCacheEntry(string version, string entryXml)
        {
            Version = version;
            EntryXml = entryXml;
        }

        public string Version { get; }

        public string EntryXml { get; }
    }

    /// <summary>
    /// Read-only queries over a LocalDependencyCache SQLite database (https://github.com/PowerShell/LocalDependencyCache).
    /// Only exact name lookups are answered here; the cache holds a subset of the Gallery, so searches must go to the server.
    /// </summary>
    internal sealed class DependencyCacheQuery
    {
        internal const int SupportedSchemaVersion = 2;

        // Mirrors V2ServerAPICalls.GetTypeFilterForRequest, which matches 'PSScript' as a substring of the Tags string.
        private const string TypeFilter = @"
            AND ($type = 0
                OR ($type = 1 AND NOT EXISTS (SELECT 1 FROM package_tags pt JOIN tags t ON t.tag_key = pt.tag_key
                                              WHERE pt.package_key = p.package_key AND t.tag_value LIKE '%PSScript%'))
                OR ($type = 2 AND EXISTS (SELECT 1 FROM package_tags pt JOIN tags t ON t.tag_key = pt.tag_key
                                          WHERE pt.package_key = p.package_key AND t.tag_value LIKE '%PSScript%')))";

        private readonly string _databasePath;

        internal DependencyCacheQuery(string databasePath)
        {
            _databasePath = databasePath;
        }

        /// <summary>
        /// Reads the schema version recorded by the producer, or 0 when the file is not a readable cache.
        /// </summary>
        internal static int GetSchemaVersion(string databasePath)
        {
            try
            {
                using SqliteConnection connection = Open(databasePath);
                using SqliteCommand command = connection.CreateCommand();
                command.CommandText = "SELECT state_value FROM sync_state WHERE state_key = 'schema_version';";
                return int.TryParse(command.ExecuteScalar() as string, out int version) ? version : 0;
            }
            catch (SqliteException)
            {
                return 0;
            }
        }

        /// <summary>
        /// Finds the cached version the Gallery reports as latest: IsAbsoluteLatestVersion when prerelease is included,
        /// otherwise IsLatestVersion.
        /// </summary>
        internal DependencyCacheEntry FindLatest(string packageName, bool includePrerelease, ResourceType type)
        {
            if (!TryGetTypeCode(type, out int typeCode))
            {
                return null;
            }

            string latestColumn = includePrerelease ? "is_absolute_latest_version" : "is_latest_version";
            return QuerySingle(
                $@"SELECT p.version, p.entry_xml
                   FROM package_ids pi
                   JOIN packages p ON p.package_id_key = pi.package_id_key
                   WHERE pi.package_id = $name AND p.{latestColumn} = 1 AND p.entry_xml IS NOT NULL {TypeFilter}
                   LIMIT 1;",
                packageName,
                normalizedVersion: null,
                typeCode);
        }

        /// <summary>
        /// Finds an exact cached version, compared by normalized version as the Gallery does.
        /// </summary>
        internal DependencyCacheEntry FindVersion(string packageName, NuGetVersion version, ResourceType type)
        {
            if (!TryGetTypeCode(type, out int typeCode))
            {
                return null;
            }

            return QuerySingle(
                $@"SELECT p.version, p.entry_xml
                   FROM package_ids pi
                   JOIN packages p ON p.package_id_key = pi.package_id_key
                   WHERE pi.package_id = $name AND p.normalized_version = $version COLLATE NOCASE AND p.entry_xml IS NOT NULL {TypeFilter}
                   LIMIT 1;",
                packageName,
                version.ToNormalizedString(),
                typeCode);
        }

        private DependencyCacheEntry QuerySingle(string sql, string packageName, string normalizedVersion, int typeCode)
        {
            using SqliteConnection connection = Open(_databasePath);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$name", packageName);
            command.Parameters.AddWithValue("$type", typeCode);
            if (normalizedVersion != null)
            {
                command.Parameters.AddWithValue("$version", normalizedVersion);
            }

            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read() ? new DependencyCacheEntry(reader.GetString(0), reader.GetString(1)) : null;
        }

        private static bool TryGetTypeCode(ResourceType type, out int typeCode)
        {
            switch (type)
            {
                case ResourceType.None:
                    typeCode = 0;
                    return true;
                case ResourceType.Module:
                    typeCode = 1;
                    return true;
                case ResourceType.Script:
                    typeCode = 2;
                    return true;
                default:
                    typeCode = -1;
                    return false;
            }
        }

        private static SqliteConnection Open(string databasePath)
        {
            string connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            var connection = new SqliteConnection(connectionString);
            connection.Open();
            return connection;
        }
    }
}
