using GSBC.ElvantoDisplay.Contracts;

namespace GSBC.ElvantoDisplay.Server.Rosters;

/// <summary>
/// What the roster planner weighs, and how much (docs/desk.md, "Roster planner"). A person's cost for a cell is the sum of
/// each feature's value times its weight: lower is better. The weights start from defaults (two sets: for a team that does
/// every service of a day, and one that doesn't) and are learned from lessons: each time a planner replaces an auto-fill
/// pick because turns should be spread more, or because someone else is a better fit, the weights take a small step
/// toward the chosen person costing less than the one auto-fill suggested (unless they already clearly do). One lesson
/// nudges; the same lesson given again and again moves them a long way. Lessons are replayed from the defaults every
/// time, in order, so forgetting one undoes it exactly; and a weight never moves past three times its default, nor
/// changes sign.
/// </summary>
public sealed class RosterWeights
{
    /// <summary>A feature: its name, what it means in words, its default weight for crews and for apart, and the reasons that teach it.</summary>
    public sealed record Feature(string Name, string Label, double Crews, double Apart, bool Spread);

    public static readonly Feature[] Features =
    [
        new("load", "Each turn in the eight weeks either side", 6, 6, true),
        new("close", "Another turn within three weeks (most within one)", 30, 30, true),
        new("month", "Each turn already that month", 8, 8, true),
        new("sameDay", "On that day's other service", -15, 60, false),
        new("samePosition", "On that day's other service, same position", -10, 0, false),
        new("unusual", "A position they seldom do", 10, 10, false),
        new("otherTeam", "A team they seldom do", 6, 6, false),
        new("notPreferred", "Not the position or team they prefer", 15, 15, false),
        new("avoid", "Each thing they'd rather not (a team, a week, someone)", 40, 40, false),
        new("with", "Each person they serve with on that day (less)", 12, 12, false),
        new("target", "Over their usual days a month (under: less)", 15, 15, true),
        new("regular", "Their position whenever they can (less)", 20, 20, false),
        new("notAdvanced", "Not advanced on it, at a service marked advanced", 150, 150, false),
    ];

    readonly Dictionary<string, double> _w;

    public IReadOnlyDictionary<string, double> Defaults { get; }

    public int Lessons { get; }

    RosterWeights(Dictionary<string, double> defaults, Dictionary<string, double> learned, int lessons)
    {
        Defaults = defaults;
        _w = learned;
        Lessons = lessons;
    }

    public double this[string name] => _w.GetValueOrDefault(name);

    public double Score(IReadOnlyDictionary<string, double> features) => features.Sum(f => f.Value * this[f.Key]);

    public List<RosterWeightView> View() =>
        [.. Features.Select(f => new RosterWeightView(f.Name, f.Label, Defaults[f.Name], Math.Round(_w[f.Name], 1)))];

    /// <summary>The weights after replaying the lessons that teach (Spread: the spreading features only; Fit: all) from the defaults.</summary>
    public static RosterWeights Learn(bool crews, IEnumerable<(string Why, IReadOnlyDictionary<string, double> Suggested, IReadOnlyDictionary<string, double> Chosen)> lessons)
    {
        Dictionary<string, double> defaults = Features.ToDictionary(f => f.Name, f => crews ? f.Crews : f.Apart);
        Dictionary<string, double> w = new(defaults);
        List<(string Why, IReadOnlyDictionary<string, double> S, IReadOnlyDictionary<string, double> C)> teach =
            [.. lessons.Where(l => l.Why is RosterWhy.Spread or RosterWhy.Fit)];
        const double margin = 5;
        foreach ((string why, var suggested, var chosen) in teach)
        {
            List<Feature> taught = [.. Features.Where(f => why == RosterWhy.Fit || f.Spread)];
            double diff = taught.Sum(f => w[f.Name] * (chosen.GetValueOrDefault(f.Name) - suggested.GetValueOrDefault(f.Name)));
            if (diff < -margin) continue;   // the chosen person already costs clearly less
            foreach (Feature f in taught)
            {
                double d = chosen.GetValueOrDefault(f.Name) - suggested.GetValueOrDefault(f.Name);
                if (d == 0) continue;
                // A step against the difference, at most 15% of the default (or of 5, for a small one) per lesson.
                double size = Math.Max(Math.Abs(defaults[f.Name]), 5);
                double step = Math.Clamp(0.1 * size * d, -0.15 * size, 0.15 * size);
                double lo = Math.Min(0, 3 * defaults[f.Name]), hi = Math.Max(0, 3 * defaults[f.Name]);
                if (defaults[f.Name] == 0) (lo, hi) = (-15, 15);
                w[f.Name] = Math.Clamp(w[f.Name] - step, lo, hi);
            }
        }
        return new RosterWeights(defaults, w, teach.Count);
    }
}
