using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GSBC.ElvantoDisplay.Server.Rosters;

/// <summary>A position in Elvanto: Department, then Team (its sub-department), then the position's own name.</summary>
public sealed record DeskPosition(string Id, string Department, string Team, string Name);

/// <summary>Someone Elvanto has rostered on a position of a service.</summary>
public sealed record DeskAssignment(string PositionId, string PersonId, string Name);

/// <summary>A service as Elvanto has it: every position on it (all departments) and who is on each.</summary>
public sealed record ElvantoService(string Id, string Name, DateTimeOffset Start, ServiceType? Type,
    IReadOnlyList<DeskPosition> Positions, IReadOnlyList<DeskAssignment> People);

/// <summary>Someone in a department in Elvanto, with the positions they're in: who Elvanto lets be rostered on each.</summary>
/// <summary>Someone in a department in Elvanto: the positions they hold there, and every department they're in (with
/// a position or not).</summary>
public sealed record ElvantoPerson(string Id, string Name, IReadOnlyList<DeskPosition> Positions, IReadOnlyList<string>? Departments = null)
{
    public bool In(string department) => Departments?.Contains(department) == true || Positions.Any(p => p.Department == department);
}

/// <summary>One fetch of what the planner needs from Elvanto: services from <see cref="From"/> on, and the department members.</summary>
public sealed record RosterData(IReadOnlyList<ElvantoService> Services, IReadOnlyList<ElvantoPerson> People, DateTimeOffset From, DateTimeOffset Fetched);

/// <summary>Elvanto's rosters and teams for the roster planner (docs/desk.md, "Roster planner"); a fake one in the tests.</summary>
public interface IRosterSource
{
    /// <summary>The last fetch if it is recent, else a new one. <paramref name="fresh"/>: fetch now, whatever the age.</summary>
    Task<RosterData> GetAsync(bool fresh = false, CancellationToken ct = default);

    /// <summary>
    /// The last fetch, however old, without waiting for one: for the screens, which ask every few seconds. Past its ten
    /// minutes, it starts a new fetch in the background. Null until there has been one.
    /// </summary>
    RosterData? Cached { get; }
}

/// <summary>
/// Reads Elvanto's services (six months back, a year and more ahead; volunteers only, no plans) and the people in any
/// department, kept for ten minutes. Elvanto's API can read rosters but has no way to write them: the plan is entered in
/// Elvanto by hand (docs/desk.md).
/// </summary>
public sealed class RosterSource(IHttpClientFactory clients, IConfiguration config, ILogger<RosterSource> log) : IRosterSource
{
    static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    static readonly TimeSpan Soonest = TimeSpan.FromSeconds(20);
    readonly SemaphoreSlim _one = new(1, 1);
    RosterData? _last;

    public RosterData? Cached
    {
        get
        {
            if ((_last is null || DateTimeOffset.UtcNow - _last.Fetched > Keep) && _one.CurrentCount > 0)
                _ = Task.Run(async () =>
                {
                    try { await GetAsync(); }
                    catch (Exception e) { log.LogWarning(e, "roster: background fetch failed"); }
                });
            return _last;
        }
    }

    public async Task<RosterData> GetAsync(bool fresh = false, CancellationToken ct = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (_last is { } last && now - last.Fetched < (fresh ? Soonest : Keep))
            return last;
        await _one.WaitAsync(ct);
        try
        {
            if (_last is { } again && DateTimeOffset.UtcNow - again.Fetched < (fresh ? Soonest : Keep))
                return again;
            DateTimeOffset local = now.ToOffset(ElvantoClient.Local);
            DateTimeOffset from = new(local.Year, local.Month, 1, 0, 0, 0, ElvantoClient.Local);
            from = from.AddMonths(-6);
            RosterData data = new(await ServicesAsync(from, now.AddDays(550), ct), await PeopleAsync(ct), from, DateTimeOffset.UtcNow);
            log.LogInformation("roster: {Services} services, {People} people in departments", data.Services.Count, data.People.Count);
            return _last = data;
        }
        finally
        {
            _one.Release();
        }
    }

    async Task<List<ElvantoService>> ServicesAsync(DateTimeOffset from, DateTimeOffset until, CancellationToken ct)
    {
        List<ElvantoService> services = [];
        for (int page = 1; ; page++)
        {
            using JsonDocument? doc = await CallAsync("services/getAll", new
            {
                page, page_size = 1000,
                start = from.UtcDateTime.ToString("yyyy-MM-dd"), end = until.UtcDateTime.ToString("yyyy-MM-dd"),
                fields = new[] { "volunteers" },
            }, ct);
            if (doc is null) break;   // Elvanto answers "no services" as an error
            JsonElement list = doc.RootElement.GetProperty("services");
            foreach (JsonElement s in Wrapped(list, "service"))
                services.Add(Service(s));
            if (!More(list, page)) break;
        }
        return [.. services.OrderBy(s => s.Start)];
    }

    internal static ElvantoService Service(JsonElement s)
    {
        List<DeskPosition> positions = [];
        List<DeskAssignment> people = [];
        foreach (JsonElement pos in Wrapped(Wrapped(s, "volunteers", "plan").FirstOrDefault(), "positions", "position"))
        {
            DeskPosition p = new(Str(pos, "position_id"), Str(pos, "department_name"), Str(pos, "sub_department_name"), Str(pos, "position_name"));
            if (p.Id.Length == 0) continue;
            positions.Add(p);
            foreach (JsonElement v in Wrapped(pos, "volunteers", "volunteer"))
                if (v.TryGetProperty("person", out JsonElement person) && Str(person, "id") is { Length: > 0 } id)
                    people.Add(new DeskAssignment(p.Id, id, Name(person)));
        }
        ServiceType? type = s.TryGetProperty("service_type", out JsonElement t) && Str(t, "id") is { Length: > 0 } tid ? new ServiceType(tid, Str(t, "name")) : null;
        DateTimeOffset start = DateTimeOffset.ParseExact(Str(s, "date"), "yyyy-MM-dd HH:mm:ss", null, System.Globalization.DateTimeStyles.AssumeUniversal);
        return new ElvantoService(Str(s, "id"), Str(s, "name"), start, type, positions, [.. people.Distinct()]);
    }

    async Task<List<ElvantoPerson>> PeopleAsync(CancellationToken ct)
    {
        List<ElvantoPerson> people = [];
        for (int page = 1; ; page++)
        {
            using JsonDocument? doc = await CallAsync("people/getAll", new { page, page_size = 1000, fields = new[] { "departments" } }, ct);
            if (doc is null) break;
            JsonElement list = doc.RootElement.GetProperty("people");
            foreach (JsonElement p in Wrapped(list, "person"))
                if (Person(p) is { } person)
                    people.Add(person);
            if (!More(list, page)) break;
        }
        return people;
    }

    internal static ElvantoPerson? Person(JsonElement p)
    {
        List<DeskPosition> positions = [];
        List<string> departments = [];
        foreach (JsonElement d in Wrapped(p, "departments", "department"))
        {
            if (Str(d, "name") is { Length: > 0 } dept) departments.Add(dept);
            foreach (JsonElement sub in Wrapped(d, "sub_departments", "sub_department"))
                foreach (JsonElement pos in Wrapped(sub, "positions", "position"))
                    if (Str(pos, "id") is { Length: > 0 } id)
                        positions.Add(new DeskPosition(id, Str(d, "name"), Str(sub, "name"), Str(pos, "name")));
        }
        return departments.Count == 0 || Str(p, "id") is not { Length: > 0 } pid ? null : new ElvantoPerson(pid, Name(p), positions, departments);
    }

    static bool More(JsonElement list, int page) =>
        list.TryGetProperty("total", out JsonElement total) && list.TryGetProperty("per_page", out JsonElement per)
        && Num(total) > page * Math.Max(1, Num(per));

    static int Num(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetInt32() : int.TryParse(e.GetString(), out int n) ? n : 0;

    async Task<JsonDocument?> CallAsync(string method, object body, CancellationToken ct)
    {
        string key = config["ELVANTO_KEY"] ?? throw new InvalidOperationException("ELVANTO_KEY is not set");
        using HttpRequestMessage req = new(HttpMethod.Post, $"https://api.elvanto.com/v1/{method}.json")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(key + ":x")));
        using HttpResponseMessage res = await clients.CreateClient(nameof(RosterSource)).SendAsync(req, ct);
        JsonDocument doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("status", out JsonElement status) && status.GetString() == "ok")
            return doc;
        string message = root.TryGetProperty("error", out JsonElement e) ? Str(e, "message") : $"HTTP {(int)res.StatusCode}";
        int code = root.TryGetProperty("error", out e) && e.TryGetProperty("code", out JsonElement c) ? Num(c) : 0;
        doc.Dispose();
        // "No services match your criteria" (404): an empty page, not a failure.
        if (code == 404 || message.StartsWith("No ", StringComparison.Ordinal))
            return null;
        throw new InvalidOperationException("Elvanto: " + message);
    }

    static string Name(JsonElement p) =>
        $"{(Str(p, "preferred_name") is { Length: > 0 } pn ? pn : Str(p, "firstname"))} {Str(p, "lastname")}".Trim();

    // Elvanto wraps lists as {"plan": [...]} and sends "" for an empty one.
    static IEnumerable<JsonElement> Wrapped(JsonElement e, params string[] path)
    {
        foreach (string p in path)
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return [];
        return e.ValueKind == JsonValueKind.Array ? e.EnumerateArray() : [];
    }

    static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
