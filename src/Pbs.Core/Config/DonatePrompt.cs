using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pbs.Core.Config;

public enum DonateAnswer { Later, Never, Donated }

/// <summary>
/// When the app may ask for a donation (as in cyberjunky's Home Assistant apps). The answer is kept in the
/// shared data folder, so it holds for every user of this computer and survives reinstalling the app.
/// </summary>
public sealed class DonatePrompt(string path)
{
    private const long Day = 86400;
    private const int FirstAskAfterDays = 14;
    // "Maybe later" waits longer each time, and stays at the last value.
    private static readonly int[] LaterDays = [30, 60, 90];

    public static DonatePrompt Default { get; } = new(Path.Combine(AppPaths.DataDirectory, "donate.json"));

    private sealed record State(double NextAt, int LaterCount, bool Done);

    private State? Load()
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (node?["next_at"] is not JsonValue next || !next.TryGetValue(out double nextAt)) return null;
            int later = node["later_count"] is JsonValue c && c.TryGetValue(out int n) ? n : 0;
            bool done = node["done"] is JsonValue d && d.TryGetValue(out bool b) && b;
            return new State(nextAt, later, done);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void Save(State state)
    {
        try
        {
            var json = new JsonObject { ["next_at"] = state.NextAt, ["later_count"] = state.LaterCount, ["done"] = state.Done };
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json.ToJsonString());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    public bool ShouldShow(double? now = null)
    {
        double t = now ?? Now;
        var state = Load();
        if (state is null)
        {
            // The first start sets the clock: nobody is asked on first use.
            Save(new State(t + FirstAskAfterDays * Day, 0, false));
            return false;
        }
        return !state.Done && t >= state.NextAt;
    }

    public void Answer(DonateAnswer answer, double? now = null)
    {
        double t = now ?? Now;
        var state = Load() ?? new State(t, 0, false);
        Save(answer == DonateAnswer.Later
            ? state with { NextAt = t + LaterDays[Math.Min(state.LaterCount, LaterDays.Length - 1)] * Day, LaterCount = state.LaterCount + 1 }
            : state with { Done = true });
    }
}
