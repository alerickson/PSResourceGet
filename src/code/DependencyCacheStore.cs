// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Microsoft.PowerShell.PSResourceGet.UtilClasses;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.PowerShell.PSResourceGet.Cmdlets
{
    /// <summary>
    /// Downloads and refreshes the local copy of the PowerShell Gallery dependency cache published by
    /// LocalDependencyCache. Any failure disables the cache for the current check, so callers fall back to the Gallery.
    /// </summary>
    internal static class DependencyCacheStore
    {
        internal const string EnableVariable = "PSRESOURCEGET_DEPENDENCY_CACHE";
        internal const string ManifestUrlVariable = "PSRESOURCEGET_DEPENDENCY_CACHE_URL";
        internal const string DirectoryVariable = "PSRESOURCEGET_DEPENDENCY_CACHE_PATH";

        private const string DefaultManifestUrl = "https://ldcache-hph7gsehcvohq-hbh9huece0ccg6dz.b02.azurefd.net/cache/latest/psgallery-cache.manifest.json";
        private const string StateFileName = "state.json";
        private const string DatabaseExtension = ".sqlite";
        private const long MaxDatabaseBytes = 256L * 1024 * 1024;

        // The producer publishes at most hourly; a client re-checks the manifest at most this often.
        private static readonly TimeSpan s_refreshInterval = TimeSpan.FromHours(1);

        // When the manifest cannot be reached, a previously downloaded cache is used for at most this long.
        private static readonly TimeSpan s_maxStaleness = TimeSpan.FromDays(7);

        // The manifest is a few hundred bytes; a slow response means the endpoint is unreachable or blocked.
        private static readonly TimeSpan s_manifestTimeout = TimeSpan.FromSeconds(5);

        private static readonly HttpClient s_httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object s_lock = new object();
        private static DependencyCacheQuery s_query;
        private static DateTime s_nextCheckUtc = DateTime.MinValue;
        private static bool s_sqliteInitialized;

        internal static bool IsEnabled
        {
            get
            {
                string value = Environment.GetEnvironmentVariable(EnableVariable);
                return string.Equals(value, "1", StringComparison.Ordinal) || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static bool IsPSGallery(PSRepositoryInfo repository)
        {
            Uri uri = repository?.Uri;
            return uri != null
                && uri.Scheme == Uri.UriSchemeHttps
                && (uri.Host.Equals("www.powershellgallery.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("powershellgallery.com", StringComparison.OrdinalIgnoreCase))
                && uri.AbsolutePath.TrimEnd('/').Equals("/api/v2", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Returns a query over the current cache, refreshing it when due, or null when the cache is unavailable.
        /// </summary>
        internal static DependencyCacheQuery GetQuery(Action<string> writeDebug)
        {
            if (!IsEnabled)
            {
                return null;
            }

            lock (s_lock)
            {
                if (DateTime.UtcNow < s_nextCheckUtc)
                {
                    return s_query;
                }

                // Set before refreshing so a failing refresh is not retried on every call.
                s_nextCheckUtc = DateTime.UtcNow + s_refreshInterval;
                try
                {
                    // Checked before any download, so machines without SQLite never fetch the cache.
                    InitializeSqlite();
                    string databasePath = Refresh(writeDebug);
                    s_query = databasePath == null ? null : new DependencyCacheQuery(databasePath);
                }
                catch (Exception e)
                {
                    writeDebug($"PowerShell Gallery dependency cache is unavailable: {e.Message}");
                    s_query = null;
                }

                return s_query;
            }
        }

        private static string Refresh(Action<string> writeDebug)
        {
            string directory = GetCacheDirectory();
            Directory.CreateDirectory(directory);
            string statePath = Path.Combine(directory, StateFileName);
            CacheState state = CacheState.TryRead(statePath) ?? new CacheState(null, DateTime.MinValue, DateTime.MinValue);
            string currentPath = state.DatabaseFile == null ? null : Path.Combine(directory, state.DatabaseFile);
            DateTime now = DateTime.UtcNow;

            // The database may have been downloaded by a PowerShellGet version that supports a different schema.
            bool haveCurrent = currentPath != null && File.Exists(currentPath)
                && DependencyCacheQuery.GetSchemaVersion(currentPath) == DependencyCacheQuery.SupportedSchemaVersion;

            if (haveCurrent && now - state.CheckedUtc < s_refreshInterval)
            {
                writeDebug($"Using PowerShell Gallery dependency cache version '{state.Version}'.");
                return currentPath;
            }

            // A check started by any process within the interval either failed or is still running.
            if (state.AttemptUtc <= now && now - state.AttemptUtc < s_refreshInterval)
            {
                if (haveCurrent && now - state.CheckedUtc < s_maxStaleness)
                {
                    writeDebug($"A recent check for a newer PowerShell Gallery dependency cache did not complete; using version '{state.Version}'.");
                    return currentPath;
                }

                writeDebug($"A recent check for the PowerShell Gallery dependency cache did not complete; not checking again until {state.AttemptUtc + s_refreshInterval:u}.");
                return null;
            }

            // Recorded before any network access, so other processes skip a check that fails or hangs.
            new CacheState(state.Version, state.CheckedUtc, now).TryWrite(statePath);

            Manifest manifest;
            try
            {
                manifest = Manifest.Download(GetManifestUrl());
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException || e is JsonException || e is InvalidDataException)
            {
                if (haveCurrent && now - state.CheckedUtc < s_maxStaleness)
                {
                    writeDebug($"Could not check for a newer PowerShell Gallery dependency cache ({e.Message}); using version '{state.Version}'.");
                    return currentPath;
                }

                throw;
            }

            if (manifest.SchemaVersion != DependencyCacheQuery.SupportedSchemaVersion)
            {
                writeDebug($"PowerShell Gallery dependency cache schema version '{manifest.SchemaVersion}' is not supported; expected '{DependencyCacheQuery.SupportedSchemaVersion}'.");
                return null;
            }

            string databaseFile = GetDatabaseFileName(manifest.Version);
            string databasePath = Path.Combine(directory, databaseFile);
            if (!File.Exists(databasePath))
            {
                writeDebug($"Downloading PowerShell Gallery dependency cache version '{manifest.Version}'.");
                DownloadDatabase(manifest, databasePath);
            }

            new CacheState(manifest.Version, DateTime.UtcNow, now).TryWrite(statePath);
            DeleteOtherDatabases(directory, databaseFile);
            writeDebug($"Using PowerShell Gallery dependency cache version '{manifest.Version}'.");
            return databasePath;
        }

        private static void DownloadDatabase(Manifest manifest, string databasePath)
        {
            string tempZip = databasePath + "." + Guid.NewGuid().ToString("N") + ".zip.tmp";
            string tempDatabase = databasePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (HttpResponseMessage response = s_httpClient.GetAsync(manifest.ArtifactUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult())
                {
                    response.EnsureSuccessStatusCode();
                    using Stream content = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                    using FileStream file = File.Create(tempZip);
                    content.CopyTo(file);
                }

                string sha256;
                using (FileStream file = File.OpenRead(tempZip))
                {
                    sha256 = Convert.ToHexString(SHA256.HashData(file));
                }

                if (!sha256.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Downloaded cache hash '{sha256}' does not match the manifest hash '{manifest.Sha256}'.");
                }

                using (ZipArchive archive = ZipFile.OpenRead(tempZip))
                {
                    ZipArchiveEntry entry = null;
                    foreach (ZipArchiveEntry candidate in archive.Entries)
                    {
                        if (candidate.FullName.EndsWith(DatabaseExtension, StringComparison.OrdinalIgnoreCase))
                        {
                            entry = candidate;
                            break;
                        }
                    }

                    if (entry == null || entry.Length > MaxDatabaseBytes)
                    {
                        throw new InvalidDataException("The cache archive does not contain a valid SQLite database.");
                    }

                    entry.ExtractToFile(tempDatabase, overwrite: true);
                }

                int schemaVersion = DependencyCacheQuery.GetSchemaVersion(tempDatabase);
                if (schemaVersion != DependencyCacheQuery.SupportedSchemaVersion)
                {
                    throw new InvalidDataException($"The downloaded cache has schema version '{schemaVersion}'; expected '{DependencyCacheQuery.SupportedSchemaVersion}'.");
                }

                try
                {
                    File.Move(tempDatabase, databasePath);
                }
                catch (IOException) when (File.Exists(databasePath))
                {
                    // Another process finished downloading the same version first.
                }
            }
            finally
            {
                TryDelete(tempZip);
                TryDelete(tempDatabase);
            }
        }

        private static void DeleteOtherDatabases(string directory, string currentFile)
        {
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(path);
                bool isCacheFile = name.EndsWith(DatabaseExtension, StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
                if (isCacheFile && !name.Equals(currentFile, StringComparison.OrdinalIgnoreCase)
                    && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(1))
                {
                    // Another process may still be reading an older version; it is removed on a later refresh.
                    TryDelete(path);
                }
            }
        }

        private static string GetDatabaseFileName(string version)
        {
            foreach (char c in version)
            {
                if (!(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '.'))
                {
                    throw new InvalidDataException($"Invalid cache version '{version}'.");
                }
            }

            return "psgallery-cache-" + version + DatabaseExtension;
        }

        private static string GetCacheDirectory()
        {
            string overridePath = Environment.GetEnvironmentVariable(DirectoryVariable);
            return !string.IsNullOrEmpty(overridePath)
                ? overridePath
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSResourceGet", "DependencyCache");
        }

        private static Uri GetManifestUrl()
        {
            string value = Environment.GetEnvironmentVariable(ManifestUrlVariable);
            return new Uri(string.IsNullOrEmpty(value) ? DefaultManifestUrl : value);
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
        }

        /// <summary>
        /// Points Microsoft.Data.Sqlite at the operating system's SQLite library instead of a bundled copy, and loads it
        /// to confirm it exists. Throws when no usable library is present, which disables the cache.
        /// </summary>
        private static void InitializeSqlite()
        {
            if (s_sqliteInitialized)
            {
                return;
            }

            // winsqlite3 uses stdcall on 32-bit Windows, but the provider calls it with cdecl; the conventions only
            // coincide on 64-bit Windows.
            if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X86)
            {
                throw new PlatformNotSupportedException("The dependency cache is not supported in 32-bit PowerShell on Windows.");
            }

            try
            {
                NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_sqlite3).Assembly, ResolveSystemSqlite);
            }
            catch (InvalidOperationException)
            {
                // A resolver is already registered for the provider assembly.
            }

            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_sqlite3());
            SQLitePCL.raw.sqlite3_libversion_number();
            s_sqliteInitialized = true;
        }

        private static IntPtr ResolveSystemSqlite(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!libraryName.Equals("sqlite3", StringComparison.Ordinal))
            {
                return IntPtr.Zero;
            }

            string[] candidates = OperatingSystem.IsWindows()
                ? new[] { Path.Combine(Environment.SystemDirectory, "winsqlite3.dll") }
                : OperatingSystem.IsMacOS()
                    ? new[] { "/usr/lib/libsqlite3.dylib", "libsqlite3.dylib" }
                    : new[] { "libsqlite3.so.0", "libsqlite3.so" };

            foreach (string candidate in candidates)
            {
                if (NativeLibrary.TryLoad(candidate, out IntPtr handle))
                {
                    return handle;
                }
            }

            // Falls back to the default search, which throws DllNotFoundException when SQLite is not installed.
            return IntPtr.Zero;
        }

        private sealed class Manifest
        {
            private Manifest(Uri artifactUrl, string version, string sha256, int schemaVersion)
            {
                ArtifactUrl = artifactUrl;
                Version = version;
                Sha256 = sha256;
                SchemaVersion = schemaVersion;
            }

            public Uri ArtifactUrl { get; }

            public string Version { get; }

            public string Sha256 { get; }

            public int SchemaVersion { get; }

            public static Manifest Download(Uri manifestUrl)
            {
                using var timeout = new CancellationTokenSource(s_manifestTimeout);
                string json = s_httpClient.GetStringAsync(manifestUrl, timeout.Token).GetAwaiter().GetResult();
                using JsonDocument document = JsonDocument.Parse(json);
                JsonElement root = document.RootElement;

                string artifactUrl = GetString(root, "artifactUrl");
                string version = GetString(root, "version");
                string sha256 = GetString(root, "sha256");

                // Manifests from before the schema was versioned have no schemaVersion and are not supported.
                int schemaVersion = root.TryGetProperty("schemaVersion", out JsonElement schema) && schema.TryGetInt32(out int value) ? value : 1;

                if (!Uri.TryCreate(artifactUrl, UriKind.Absolute, out Uri artifactUri) || artifactUri.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidDataException($"The cache manifest has an invalid artifact URL '{artifactUrl}'.");
                }

                return new Manifest(artifactUri, version, sha256, schemaVersion);
            }

            private static string GetString(JsonElement root, string name)
                => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(value.GetString())
                    ? value.GetString()
                    : throw new InvalidDataException($"The cache manifest is missing '{name}'.");
        }

        private sealed class CacheState
        {
            public CacheState(string version, DateTime checkedUtc, DateTime attemptUtc)
            {
                Version = version;
                DatabaseFile = version == null ? null : GetDatabaseFileName(version);
                CheckedUtc = checkedUtc;
                AttemptUtc = attemptUtc;
            }

            /// <summary>The cache version downloaded by the last successful check, or null before the first one.</summary>
            public string Version { get; }

            public string DatabaseFile { get; }

            /// <summary>When the manifest was last read successfully.</summary>
            public DateTime CheckedUtc { get; }

            /// <summary>When any process last started a manifest check, successful or not.</summary>
            public DateTime AttemptUtc { get; }

            public static CacheState TryRead(string path)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return null;
                    }

                    using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                    JsonElement root = document.RootElement;
                    string version = root.TryGetProperty("version", out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    return new CacheState(version, GetTime(root, "checkedUtc"), GetTime(root, "attemptUtc"));
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is InvalidOperationException || e is KeyNotFoundException || e is FormatException || e is InvalidDataException)
                {
                    return null;
                }
            }

            public void TryWrite(string path)
            {
                string tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(tempPath, JsonSerializer.Serialize(new { version = Version, checkedUtc = CheckedUtc, attemptUtc = AttemptUtc }));
                    File.Move(tempPath, path, overwrite: true);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    TryDelete(tempPath);
                }
            }

            private static DateTime GetTime(JsonElement root, string name)
                => root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
                    ? value.GetDateTime().ToUniversalTime()
                    : DateTime.MinValue;
        }
    }
}
