using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace GSBC.ElvantoDisplay.Server.Songs;

/// <summary>
/// The church's ProPresenter, read through its network API (Preferences → Network) at the host and port on the songs settings.
/// Unauthenticated, as ProPresenter's API is, and only on the church network: the server sits on the same LAN.
/// <para>
/// <b>Read only, on purpose.</b> This is the machine putting words on screen during a service, and its API acts on plain GETs
/// too (<c>…/trigger</c>, <c>…/focus</c>, <c>/v1/clear/…</c>, timers). Only the four read routes below are ever called; add
/// nothing that changes ProPresenter without the owner asking for it.
/// </para>
/// <para>
/// Proven against ProPresenter 21.4 (.pro files) on 2026-12-13. ProPresenter 22's cloud workspaces answer the same routes
/// (seen in GSBC.ImpactKids), but its API sees only the open workspace: see docs/songs.md before upgrading.
/// </para>
/// </summary>
public interface IProPresenter
{
    /// <summary>"ProPresenter 21.4"; throws when it doesn't answer (closed, network off, wrong address).</summary>
    Task<string> VersionAsync(string host, int port, CancellationToken ct);

    Task<List<ProPresenterApi.Library>> LibrariesAsync(string host, int port, CancellationToken ct);

    /// <summary>The presentations in one library. Their names here can carry an arrangement ("10,000 Reasons - [ Default ]").</summary>
    Task<List<ProPresenterApi.Item>> LibraryAsync(string host, int port, string libraryUuid, CancellationToken ct);

    Task<ProPresenterApi.Presentation> PresentationAsync(string host, int port, string uuid, CancellationToken ct);
}

public sealed class ProPresenterApi(HttpClient http) : IProPresenter
{
    static Uri At(string host, int port, string path) => new($"http://{host}:{port}/{path}");

    public async Task<string> VersionAsync(string host, int port, CancellationToken ct) =>
        (await http.GetFromJsonAsync<VersionResponse>(At(host, port, "version"), ct))?.HostDescription ?? "ProPresenter";

    public async Task<List<Library>> LibrariesAsync(string host, int port, CancellationToken ct) =>
        await http.GetFromJsonAsync<List<Library>>(At(host, port, "v1/libraries"), ct) ?? [];

    public async Task<List<Item>> LibraryAsync(string host, int port, string libraryUuid, CancellationToken ct) =>
        (await http.GetFromJsonAsync<Items>(At(host, port, $"v1/library/{Uri.EscapeDataString(libraryUuid)}"), ct))?.List ?? [];

    public async Task<Presentation> PresentationAsync(string host, int port, string uuid, CancellationToken ct) =>
        (await http.GetFromJsonAsync<PresentationResponse>(At(host, port, $"v1/presentation/{Uri.EscapeDataString(uuid)}"), ct))?.Presentation
        ?? throw new HttpRequestException($"ProPresenter sent no presentation for {uuid}");

    sealed record VersionResponse([property: JsonPropertyName("host_description")] string? HostDescription);

    public sealed record Library([property: JsonPropertyName("uuid")] string Uuid, [property: JsonPropertyName("name")] string Name);

    public sealed record Item([property: JsonPropertyName("uuid")] string Uuid, [property: JsonPropertyName("name")] string Name);

    sealed record Items([property: JsonPropertyName("items")] List<Item>? List);

    sealed record PresentationResponse([property: JsonPropertyName("presentation")] Presentation? Presentation);

    /// <summary>
    /// <c>/v1/presentation/{uuid}</c>, the parts the song library uses. On 21.4 a song may have several groups of one name
    /// ("Chorus" with different words), each its own uuid; arrangements list group uuids in singing order.
    /// ProPresenter 22 also lists a made-up "Master" arrangement carrying the presentation's own uuid: dropped.
    /// </summary>
    public sealed record Presentation(
        [property: JsonPropertyName("id")] Item Id,
        [property: JsonPropertyName("groups")] List<Group>? Groups,
        [property: JsonPropertyName("arrangements")] List<Arrangement>? Arrangements,
        [property: JsonPropertyName("current_arrangement")] string? CurrentArrangement);

    public sealed record Group(
        [property: JsonPropertyName("uuid")] string Uuid,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("color")] Colour? Color,
        [property: JsonPropertyName("slides")] List<Slide>? Slides);

    /// <summary>Each channel 0 to 1.</summary>
    public sealed record Colour(
        [property: JsonPropertyName("red")] double Red,
        [property: JsonPropertyName("green")] double Green,
        [property: JsonPropertyName("blue")] double Blue);

    public sealed record Slide([property: JsonPropertyName("text")] string? Text, [property: JsonPropertyName("enabled")] bool? Enabled = null);

    public sealed record Arrangement([property: JsonPropertyName("id")] Item Id, [property: JsonPropertyName("groups")] List<string>? Groups);
}
