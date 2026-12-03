// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Microsoft.PowerShell.PSResourceGet.UtilClasses;
using NuGet.Versioning;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Management.Automation;
using System.Net;
using System.Threading.Tasks;

namespace Microsoft.PowerShell.PSResourceGet.Cmdlets
{
    /// <summary>
    /// PowerShell Gallery V2 calls that answer exact-name lookups from the local dependency cache when it holds the
    /// answer, and otherwise call the Gallery. Cached results are the Gallery's own entry XML, so they parse identically.
    /// Searches (wildcards, tags, commands, DSC resources, all versions in a range) always go to the Gallery,
    /// because the cache only holds the most popular packages and their dependencies.
    /// </summary>
    internal sealed class CachedV2ServerAPICalls : V2ServerAPICalls
    {
        private const string FeedStart = "<?xml version=\"1.0\" encoding=\"utf-8\"?><feed xmlns=\"http://www.w3.org/2005/Atom\" xmlns:d=\"http://schemas.microsoft.com/ado/2007/08/dataservices\" xmlns:m=\"http://schemas.microsoft.com/ado/2007/08/dataservices/metadata\">";
        private const string FeedEnd = "</feed>";

        private readonly PSCmdlet _cmdletPassedIn;

        public CachedV2ServerAPICalls(PSRepositoryInfo repository, PSCmdlet cmdletPassedIn, NetworkCredential networkCredential, string userAgentString)
            : base(repository, cmdletPassedIn, networkCredential, userAgentString)
        {
            _cmdletPassedIn = cmdletPassedIn;
        }

        public override FindResults FindName(string packageName, bool includePrerelease, ResourceType type, out ErrorRecord errRecord)
        {
            if (TryFind(query => query.FindLatest(packageName, includePrerelease, type), packageName, _cmdletPassedIn.WriteDebug, out FindResults results))
            {
                errRecord = null;
                return results;
            }

            return base.FindName(packageName, includePrerelease, type, out errRecord);
        }

        public override Task<FindResults> FindNameAsync(string packageName, bool includePrerelease, ResourceType type, ConcurrentQueue<ErrorRecord> errorMsgs, ConcurrentQueue<string> warningMsgs, ConcurrentQueue<string> debugMsgs, ConcurrentQueue<string> verboseMsgs)
        {
            if (TryFind(query => query.FindLatest(packageName, includePrerelease, type), packageName, debugMsgs.Enqueue, out FindResults results))
            {
                return Task.FromResult(results);
            }

            return base.FindNameAsync(packageName, includePrerelease, type, errorMsgs, warningMsgs, debugMsgs, verboseMsgs);
        }

        public override FindResults FindVersion(string packageName, string version, ResourceType type, out ErrorRecord errRecord)
        {
            if (NuGetVersion.TryParse(version, out NuGetVersion nugetVersion)
                && TryFind(query => query.FindVersion(packageName, nugetVersion, type), packageName, _cmdletPassedIn.WriteDebug, out FindResults results))
            {
                errRecord = null;
                return results;
            }

            return base.FindVersion(packageName, version, type, out errRecord);
        }

        public override Task<FindResults> FindVersionAsync(string packageName, string version, ResourceType type, ConcurrentQueue<ErrorRecord> errorMsgs, ConcurrentQueue<string> warningMsgs, ConcurrentQueue<string> debugMsgs, ConcurrentQueue<string> verboseMsgs)
        {
            if (NuGetVersion.TryParse(version, out NuGetVersion nugetVersion)
                && TryFind(query => query.FindVersion(packageName, nugetVersion, type), packageName, debugMsgs.Enqueue, out FindResults results))
            {
                return Task.FromResult(results);
            }

            return base.FindVersionAsync(packageName, version, type, errorMsgs, warningMsgs, debugMsgs, verboseMsgs);
        }

        public override FindResults FindVersionGlobbing(string packageName, VersionRange versionRange, bool includePrerelease, ResourceType type, bool getOnlyLatest, out ErrorRecord errRecord)
        {
            if (getOnlyLatest
                && TryFind(query => FindLatestInRange(query, packageName, versionRange, includePrerelease, type), packageName, _cmdletPassedIn.WriteDebug, out FindResults results))
            {
                errRecord = null;
                return results;
            }

            return base.FindVersionGlobbing(packageName, versionRange, includePrerelease, type, getOnlyLatest, out errRecord);
        }

        public override Task<FindResults> FindVersionGlobbingAsync(string packageName, VersionRange versionRange, bool includePrerelease, ResourceType type, bool getOnlyLatest, ConcurrentQueue<ErrorRecord> errorMsgs, ConcurrentQueue<string> warningMsgs, ConcurrentQueue<string> debugMsgs, ConcurrentQueue<string> verboseMsgs)
        {
            if (getOnlyLatest
                && TryFind(query => FindLatestInRange(query, packageName, versionRange, includePrerelease, type), packageName, debugMsgs.Enqueue, out FindResults results))
            {
                return Task.FromResult(results);
            }

            return base.FindVersionGlobbingAsync(packageName, versionRange, includePrerelease, type, getOnlyLatest, errorMsgs, warningMsgs, debugMsgs, verboseMsgs);
        }

        /// <summary>
        /// The cached latest version is the highest version overall, so when it satisfies the range it is also the
        /// highest version in the range. Otherwise the answer may be a version the cache does not hold.
        /// </summary>
        private static DependencyCacheEntry FindLatestInRange(DependencyCacheQuery query, string packageName, VersionRange versionRange, bool includePrerelease, ResourceType type)
        {
            // V2ServerAPICalls only applies the Script type filter to version-range requests.
            DependencyCacheEntry latest = query.FindLatest(packageName, includePrerelease, type == ResourceType.Script ? ResourceType.Script : ResourceType.None);
            return latest != null
                && NuGetVersion.TryParse(latest.Version, out NuGetVersion latestVersion)
                && (includePrerelease || !latestVersion.IsPrerelease)
                && versionRange.Satisfies(latestVersion)
                ? latest
                : null;
        }

        private static bool TryFind(Func<DependencyCacheQuery, DependencyCacheEntry> lookup, string packageName, Action<string> writeDebug, out FindResults results)
        {
            results = null;
            if (string.IsNullOrEmpty(packageName) || WildcardPattern.ContainsWildcardCharacters(packageName))
            {
                return false;
            }

            DependencyCacheQuery query = DependencyCacheStore.GetQuery(writeDebug);
            if (query == null)
            {
                return false;
            }

            DependencyCacheEntry entry;
            try
            {
                entry = lookup(query);
            }
            catch (Exception e)
            {
                writeDebug($"PowerShell Gallery dependency cache lookup for '{packageName}' failed: {e.Message}");
                return false;
            }

            if (entry == null)
            {
                return false;
            }

            writeDebug($"Found '{packageName}' version '{entry.Version}' in the PowerShell Gallery dependency cache.");
            results = new FindResults(
                stringResponse: new[] { FeedStart + entry.EntryXml + FeedEnd },
                hashtableResponse: Array.Empty<Hashtable>(),
                responseType: FindResponseType.ResponseString);
            return true;
        }
    }
}
