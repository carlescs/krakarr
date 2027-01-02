using System.Text.Json;
using Krakarr.Core.Plugins;
using Krakarr.Downloads.Clients;

namespace Krakarr.Downloads.Tests;

internal static class Values
{
    public static PluginValues Of(params (string Key, string Value)[] values) =>
        new(values.Select(v => KeyValuePair.Create(v.Key, JsonSerializer.SerializeToElement(v.Value))));
}

/// <summary>Clients as if their plugins were loaded; <see cref="Loaded"/> can change like plugins come and go.</summary>
internal sealed class FakeDirectory(params IDownloadClient[] clients) : DownloadClientDirectory(null)
{
    public List<IDownloadClient> Loaded { get; } = [.. clients];

    public override IReadOnlyList<IDownloadClient> Clients => Loaded;
}

/// <summary>An external client that isn't qBittorrent: it has its own ids and no seeding limits.</summary>
internal sealed class FakeDownloadClient(string name = "fake") : IDownloadClient
{
    public List<ClientDownload> Downloads { get; } = [];
    public List<string> Calls { get; } = [];
    public NewDownload? Added { get; private set; }
    /// <summary>When set, listing fails with this message.</summary>
    public string? Failure { get; set; }
    /// <summary>When set, listing waits for it.</summary>
    public Task? Blocked { get; set; }

    public string Name => name;
    public string DisplayName => "Fake client";
    public DownloadClientDescriptor Descriptor { get; init; } = new(
        [
            new() { Key = "url", Label = "URL", Type = PluginFieldType.Url, Required = true },
            new() { Key = "key", Label = "Key", Type = PluginFieldType.Secret },
        ],
        DownloadClientFeatures.Torrents);

    public string? Problem(PluginValues settings) => null;
    public string? Scope(PluginValues settings) => null;
    public Task<DownloadClientTestResult> TestAsync(PluginValues settings, CancellationToken ct = default) => Task.FromResult(new DownloadClientTestResult(true, "1", null));

    public async Task<IReadOnlyList<ClientDownload>> ListAsync(PluginValues settings, CancellationToken ct = default)
    {
        Calls.Add("list");
        if (Blocked is not null) await Blocked.WaitAsync(ct);
        return Failure is null ? [.. Downloads] : throw new DownloadClientException(Failure);
    }

    public Task<string?> AddAsync(PluginValues settings, NewDownload download, CancellationToken ct = default)
    {
        Added = download;
        return Task.FromResult<string?>("job-1");
    }

    public Task PauseAsync(PluginValues settings, string id, CancellationToken ct = default) => Record("pause " + id);
    public Task ResumeAsync(PluginValues settings, string id, CancellationToken ct = default) => Record("resume " + id);
    public Task RemoveAsync(PluginValues settings, string id, bool deleteData, CancellationToken ct = default) => Record($"remove {id} {deleteData}");

    public Task<IReadOnlyList<ClientFile>> FilesAsync(PluginValues settings, string id, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ClientFile>>([new(@"Show\e1.mkv", 5)]);

    public Task<TorrentDetails?> DetailsAsync(PluginValues settings, string id, TorrentStatus status, CancellationToken ct = default) =>
        Task.FromResult<TorrentDetails?>(new TorrentDetails { Status = status, Client = DisplayName });

    private Task Record(string call)
    {
        Calls.Add(call);
        return Task.CompletedTask;
    }
}
