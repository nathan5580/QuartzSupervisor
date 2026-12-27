using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using Quartz.Extensibility;

namespace QuartzSupervisor.Integration;

/// <summary>Additional restrictions advertised by a configured scheduler API.</summary>
public interface ISchedulerTargetPolicy
{
    ValueTask<bool> SupportsAsync(string key, DashboardPermission permission, CancellationToken ct);
}

/// <summary>Shares service-level discovery only. Every list and operation still passes the caller's access check.</summary>
internal sealed class RemoteDirectory(IHttpClientFactory clients, IOptions<SchedulerDashboardOptions> options, ILogger<RemoteDirectory> logger) : ISchedulerTargetPolicy
{
    private sealed record Listing(string Name, string? Status, string? Target, string? Adapter, bool? CanOperate, bool? Events);
    private sealed record Snapshot(DateTimeOffset Expires, IReadOnlyList<SchedulerSummary> Items);

    private sealed class Source(QuartzApi api)
    {
        public QuartzApi Api { get; } = api;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public volatile Snapshot? Cached;
    }

    private readonly Dictionary<string, Source> _sources = options.Value.Apis.ToDictionary(a => a.Name, a => new Source(a), StringComparer.Ordinal);

    public QuartzApi? Api(string key)
    {
        var index = key.IndexOf('/');
        return index > 0 && _sources.TryGetValue(key[..index], out var source) ? source.Api : null;
    }

    public async ValueTask<bool> SupportsAsync(string key, DashboardPermission permission, CancellationToken ct)
    {
        if (permission is DashboardPermission.View or DashboardPermission.ViewLogs or DashboardPermission.ViewAudit || Api(key) is not { } api) return true;
        if (api.ReadOnly) return false;
        var target = await RequireAsync(api, key, ct).ConfigureAwait(false);
        return !target.ReadOnly && !(target.IsBridge && permission == DashboardPermission.Administer);
    }

    public async Task<IReadOnlyList<SchedulerSummary>> ListAsync(bool refresh, CancellationToken ct)
    {
        var pages = await Task.WhenAll(_sources.Values.Select(s => ReadAsync(s, refresh, ct))).ConfigureAwait(false);
        return pages.SelectMany(p => p).ToArray();
    }

    public async ValueTask<SchedulerSummary> RequireAsync(QuartzApi api, string key, CancellationToken ct)
    {
        var items = await ReadAsync(_sources[api.Name], false, ct).ConfigureAwait(false);
        var target = items.FirstOrDefault(x => x.Name == key && !x.IsEndpoint);
        if (target is null) throw new KeyNotFoundException("This scheduler is not listed by its API. Refresh the scheduler list.");
        if (target.Issue is not null) throw new HttpRequestException(target.Issue);
        return target;
    }

    public IEnumerable<string> Snapshots()
    {
        foreach (var source in _sources.Values)
            if (source.Cached is { } snapshot)
                foreach (var item in snapshot.Items)
                    if (!item.IsEndpoint && (!item.SupportsEvents || !source.Api.Events || item.Issue is not null))
                        yield return item.Name;
    }

    public IEnumerable<(string Key, string Name, string Client, string? Gateway)> Streams()
    {
        foreach (var source in _sources.Values)
        {
            if (!source.Api.Events || source.Cached is not { } last) continue;
            foreach (var item in last.Items)
                if (!item.IsEndpoint && item.Issue is null && item.SupportsEvents)
                    yield return (item.Name, item.NativeName, source.Api.ClientName, item.GatewayTarget);
        }
    }

    private async Task<IReadOnlyList<SchedulerSummary>> ReadAsync(Source source, bool refresh, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var previous = source.Cached;
        if (!refresh && previous is not null && previous.Expires > DateTimeOffset.UtcNow) return previous.Items;
        await source.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (source.Cached is { } updated && !ReferenceEquals(previous, updated)) return updated.Items;
            var api = source.Api;
            IReadOnlyList<SchedulerSummary> items;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                using var client = Client(api);
                items = await DiscoverAsync(api, client, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                logger.LogWarning("Quartz API {Api} discovery failed ({ErrorType})", api.Name, ex.GetType().Name);
                var known = previous?.Items ?? api.Schedulers.DefaultIfEmpty("").Select(name =>
                    new SchedulerSummary(api.Key(name), "Unavailable") { Api = api.Name }).ToArray();
                items = known.Select(i => i with { Status = "Unavailable", Issue = Reason(ex) }).ToArray();
            }

            var seconds = items.Any(i => i.Issue is not null) ? 5 : 20;
            source.Cached = new(DateTimeOffset.UtcNow.AddSeconds(seconds), items);
            return items;
        }
        finally { source.Gate.Release(); }
    }

    private static async Task<IReadOnlyList<SchedulerSummary>> DiscoverAsync(QuartzApi api, HttpClient client, CancellationToken ct)
    {
        Listing[] listing;
        try
        {
            listing = await client.GetFromJsonAsync<Listing[]>("schedulers", ct).ConfigureAwait(false) ?? throw new JsonException();
        }
        catch (HttpRequestException ex) when (api.Schedulers.Count > 0 && ex.StatusCode is HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.Unauthorized)
        {
            // Some native servers authorize individual schedulers but withhold the collection.
            return await ProbeNamesAsync(api, client, ct).ConfigureAwait(false);
        }

        if (listing.Any(s => s is null || !QuartzApi.ValidName(s.Name) || s.Target is not null && !QuartzApi.ValidName(s.Target))
            || listing.Select(s => (s.Target, s.Name)).Distinct().Count() != listing.Length)
            throw new JsonException();

        var summaries = listing.Select(s => new SchedulerSummary(api.Key(s.Target is null ? s.Name : s.Target + "/" + s.Name), s.Status ?? "Unknown")
        {
            Api = api.Name,
            GatewayTarget = s.Target,
            IsBridge = s.Adapter == "quartz3",
            SupportsEvents = s.Events ?? s.Adapter != "quartz3",
            ReadOnly = api.ReadOnly || s.CanOperate is false
        }).ToArray();
        if (api.Schedulers.Count != 0)
        {
            var available = summaries.ToDictionary(s => s.Name, StringComparer.Ordinal);
            return api.Schedulers.Select(name => available.GetValueOrDefault(api.Key(name)) ??
                new SchedulerSummary(api.Key(name), "Unavailable") { Api = api.Name, Issue = "The API did not list this scheduler." }).ToArray();
        }
        if (summaries.Length == 0)
            return [new(api.Key(""), "Empty") { Api = api.Name, Issue = "No schedulers are visible to the API client." }];
        return summaries;
    }

    private static async Task<SchedulerSummary[]> ProbeNamesAsync(QuartzApi api, HttpClient client, CancellationToken ct)
    {
        var results = new SchedulerSummary[api.Schedulers.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, results.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = ct }, async (index, token) =>
            {
                var name = api.Schedulers[index];
                try
                {
                    if (name.Contains('/')) throw new NotSupportedException("Gateway targets require discovery.");
                    var scheduler = new HttpScheduler(name, client);
                    results[index] = new(api.Key(name), (await scheduler.GetStatus(token).ConfigureAwait(false)).ToString())
                    { Api = api.Name, ReadOnly = api.ReadOnly };
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    results[index] = new(api.Key(name), "Unavailable") { Api = api.Name, Issue = Reason(ex) };
                }
            }).ConfigureAwait(false);
        return results;
    }

    internal HttpClient Client(QuartzApi api)
    {
        var client = clients.CreateClient(api.ClientName);
        if (client.BaseAddress is not { } address || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
        {
            client.Dispose();
            throw new InvalidOperationException("Configure the named client with an API base address.");
        }
        if (!address.AbsoluteUri.EndsWith('/')) client.BaseAddress = new Uri(address.AbsoluteUri + "/");
        return client;
    }

    private static string Reason(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "The API refused access. Check the service credentials.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "Quartz API not found. Check the configured base path.",
        OperationCanceledException => "The API did not respond in time.",
        JsonException => "Unexpected scheduler list. Check the API version and route.",
        _ => "Could not connect. Check the API address and credentials."
    };
}

/// <summary>
/// Quartz keys the native HTTP scheduler and its history store by the server's name. Give each
/// connection a separate, scoped Quartz registry so duplicate remote names never enter the host DI.
/// </summary>
internal sealed class RemoteConnections(RemoteDirectory directory) : IAsyncDisposable
{
    private readonly Dictionary<string, ServiceProvider> _providers = new(StringComparer.Ordinal);

    private ServiceProvider Provider(QuartzApi api, string key)
    {
        lock (_providers)
        {
            if (_providers.TryGetValue(key, out var existing)) return existing;
            var services = new ServiceCollection();
            services.AddSingleton(_ => directory.Client(api));
            var address = SchedulerRef.Parse(key[(api.Name.Length + 1)..]);
            services.AddQuartzHttpClient(o =>
            {
                o.SchedulerName = address.SchedulerName;
                o.GatewayTarget = address.Target;
                o.CreateHttpClient = sp => sp.GetRequiredService<HttpClient>();
            });
            return _providers[key] = services.BuildServiceProvider();
        }
    }

    internal IScheduler Scheduler(QuartzApi api, string key) =>
        Provider(api, key).GetRequiredKeyedService<IScheduler>(key[(key.LastIndexOf('/') + 1)..]);

    internal IExecutionHistoryStore? History(QuartzApi api, string key) =>
        Provider(api, key).GetKeyedService<IExecutionHistoryStore>(key[(key.LastIndexOf('/') + 1)..]);

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in _providers.Values) await provider.DisposeAsync().ConfigureAwait(false);
    }
}
