using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KeePassLib;

namespace FaviconExtractor
{
    // Per-plugin external dependencies. The production workflow keeps its candidate ordering,
    // normalization, assignment and cleanup; tests can supply deterministic network responses.
    internal sealed class FaviconWorkflowServices
    {
        internal Func<string, CancellationToken, Action<string>, bool, Task<HtmlFaviconDiscoveryResult>> Discover =
            (url, token, status, external) => FaviconDiscoveryService.DiscoverAsync(url, token, status, external);
        internal Func<Uri, CancellationToken, bool, Task<byte[]>> Download = CandidatePreparation.DownloadAsync;
        internal Func<Uri, CancellationToken, Task<List<FaviconCandidate>>> DiscoverRescue = ExternalFaviconServiceDiscoverer.DiscoverAsync;
        internal Func<string, bool, Action<PreparedIcon>, Action<string>, CancellationToken, bool, Task<AlternativeIconSearchResult>> SearchAlternatives =
            (url, direct, result, status, token, external) =>
                AlternativeIconSearch.SearchAsync(url, direct, result, status, token, useExternalServices: external);
        internal Action<PwEntry> RefreshIcons;
    }
}
