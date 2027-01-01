using System.Text.Json;

namespace SoundSocket.Settings;

/// <summary>The comparisons a Rack compare block can make.</summary>
public static class RackCompareOps
{
    public const string Greater = "gt", Less = "lt", Equal = "eq", NotEqual = "ne", AtLeast = "ge", AtMost = "le";
    public const string Default = Greater;
    public static string Clean(string? op) => op is Greater or Less or Equal or NotEqual or AtLeast or AtMost ? op : Default;
}

/// <summary>A value that a Rack wire sets on a pedal: prop is mute, bypass or level. Bool values are 1 or 0.</summary>
public sealed record PedalSet(string NodeId, string Prop, double Value);

/// <summary>
/// Part of a chain that runs later: fire the exec output of NodeId, Times times in all, Interval seconds apart.
/// A Delay is one fire after its wait; a Repeat is its first fire now plus the rest as waits.
/// </summary>
public sealed record RackWait(string NodeId, int Times, double Interval);

/// <summary>What a run produced: the steps to do now, and the parts of the chain to run later.</summary>
public sealed record RackRun(List<RackStep> Steps, List<RackWait> Waits);

/// <summary>One thing a Rack chain does: run an action on a target, or set a slider to a number.</summary>
public sealed record RackStep(string? Target, string? Action, double Level = 0);

/// <summary>
/// Runs the Rack blocks on the canvas. A trigger block starts a chain: exec wires carry it from block to block,
/// gates pass it on only while their condition is true, and bool/number wires give the values that conditions
/// and sliders use. Pure logic: it reads the graph and returns the steps to run, so it can be tested on its own.
/// </summary>
public static class RackGraph
{
    /// <summary>How deep a chain of wires may go. Loops are blocked when wiring, so this only guards bad files.</summary>
    public const int MaxDepth = 48;

    private sealed class Ctx
    {
        public required GraphConfig G { get; init; }
        public required Dictionary<string, NodeConfig> By { get; init; }
        public required Dictionary<string, double> Counters { get; init; }
        public List<RackWait> Waits { get; } = new();
    }

    /// <summary>Runs the chain wired from a trigger block and returns the steps in order. Counters change in place.</summary>
    public static List<RackStep> Run(GraphConfig g, string triggerId, Dictionary<string, double> counters) =>
        RunWithWaits(g, triggerId, counters).Steps;

    /// <summary>Like Run, and also returns the parts of the chain that a Delay or Repeat holds back for later.</summary>
    public static RackRun RunWithWaits(GraphConfig g, string triggerId, Dictionary<string, double> counters)
    {
        var ctx = Make(g, counters);
        var steps = new List<RackStep>();
        if (ctx.By.TryGetValue(triggerId, out var trig) && NodeTypes.IsRackTrigger(trig.Type))
            Exec(ctx, trig.Id, steps, 0);
        return new RackRun(steps, ctx.Waits);
    }

    /// <summary>Runs one held-back part of a chain when its time comes.</summary>
    public static RackRun RunWait(GraphConfig g, RackWait wait, Dictionary<string, double> counters)
    {
        var ctx = Make(g, counters);
        var steps = new List<RackStep>();
        if (!ctx.By.TryGetValue(wait.NodeId, out var n)) return new RackRun(steps, ctx.Waits);
        Exec(ctx, n.Id, steps, 0);
        if (wait.Times > 1) ctx.Waits.Add(new RackWait(n.Id, wait.Times - 1, wait.Interval));
        return new RackRun(steps, ctx.Waits);
    }

    /// <summary>The trigger blocks that start by key press, with their keys.</summary>
    public static IEnumerable<NodeConfig> KeyTriggers(GraphConfig g) =>
        g.Nodes.Where(n => n.Type == NodeTypes.RackKey && !string.IsNullOrWhiteSpace(n.RackKeys));

    /// <summary>The timer trigger blocks, with how often each fires (clamped to a sane range).</summary>
    public static IEnumerable<NodeConfig> TimerTriggers(GraphConfig g) =>
        g.Nodes.Where(n => n.Type == NodeTypes.RackTimer);

    public static double Seconds(NodeConfig n) => double.IsNaN(n.RackSeconds) ? 10 : Math.Clamp(n.RackSeconds, 0.5, 86400);

    /// <summary>Everything about the Rack blocks and their wires that changes what they do. Compared on save.</summary>
    public static string Signature(GraphConfig g)
    {
        var nodes = g.Nodes.Where(n => NodeTypes.IsRack(n.Type) || NodeTypes.IsRackTrigger(n.Type))
            .Select(n => new { n.Id, n.Type, n.RackKeys, n.RackSeconds, n.RackTarget, n.RackValue, n.RackOp });
        var ids = nodes.Select(n => n.Id).ToHashSet();
        var links = g.Links.Where(l => ids.Contains(l.From) && ids.Contains(l.To) && l.FromPort != null && l.ToPort != null)
            .Select(l => new { l.Id, l.From, l.To, l.FromPort, l.ToPort });
        return JsonSerializer.Serialize(new { nodes, links });
    }

    private static Ctx Make(GraphConfig g, Dictionary<string, double> counters) => new()
    {
        G = g,
        By = g.Nodes.ToDictionary(n => n.Id),
        Counters = counters,
    };

    /// <summary>The block wired into one input socket of a block (null: nothing is wired there).</summary>
    private static NodeConfig? Source(Ctx c, string toId, string socket, string kind)
    {
        foreach (var l in c.G.Links)
        {
            if (l.To != toId || l.ToPort != socket || l.FromPort != kind) continue;
            if (c.By.TryGetValue(l.From, out var from) && NodeTypes.RackOutput(from.Type) == kind) return from;
        }
        return null;
    }

    private static void Exec(Ctx c, string fromId, List<RackStep> steps, int depth)
    {
        if (depth > MaxDepth) return;
        foreach (var l in c.G.Links)
        {
            if (l.From != fromId || l.FromPort != Ports.Exec || l.ToPort == null) continue;
            if (c.By.TryGetValue(l.To, out var node)) Step(c, node, l.ToPort, steps, depth + 1);
        }
    }

    private static void Step(Ctx c, NodeConfig n, string socket, List<RackStep> steps, int depth)
    {
        if (depth > MaxDepth) return;
        switch (n.Type)
        {
            case NodeTypes.RackSetSlider when socket == "in":
                steps.Add(new RackStep(n.RackTarget, null, Num(c, n.Id, "value", depth)));
                break;
            case NodeTypes.RackGate when socket == "in":
                if (Bool(c, n.Id, "cond", depth)) Exec(c, n.Id, steps, depth);
                break;
            case NodeTypes.RackDelay when socket == "in":
                c.Waits.Add(new RackWait(n.Id, 1, Math.Clamp(double.IsNaN(n.RackSeconds) ? 1 : n.RackSeconds, 0, 86400)));
                break;
            case NodeTypes.RackRepeat when socket == "in":
                int times = Math.Clamp((int)Math.Round(double.IsNaN(n.RackValue) ? 1 : n.RackValue), 1, 1000);
                double every = Math.Clamp(double.IsNaN(n.RackSeconds) ? 1 : n.RackSeconds, 0.5, 86400);
                Exec(c, n.Id, steps, depth); // the first fire is now
                if (times > 1) c.Waits.Add(new RackWait(n.Id, times - 1, every));
                break;
            case NodeTypes.RackCounter when socket == "inc":
                c.Counters[n.Id] = (c.Counters.TryGetValue(n.Id, out var up) ? up : 0) + 1;
                break;
            case NodeTypes.RackCounter when socket == "reset":
                c.Counters[n.Id] = 0;
                break;
            default:
                var action = NodeTypes.RackActionOf(n.Type);
                if (action != null && socket == "in") steps.Add(new RackStep(n.RackTarget, action));
                break;
        }
    }

    private static bool Bool(Ctx c, string id, string socket, int depth)
    {
        if (depth > MaxDepth) return false;
        var src = Source(c, id, socket, Ports.Bool);
        return src != null && BoolOut(c, src, depth + 1);
    }

    private static double Num(Ctx c, string id, string socket, int depth)
    {
        if (depth > MaxDepth) return 0;
        var src = Source(c, id, socket, Ports.Num);
        return src == null ? 0 : NumOut(c, src, depth + 1);
    }

    private static bool BoolOut(Ctx c, NodeConfig n, int depth) => n.Type switch
    {
        NodeTypes.RackAnd => Bool(c, n.Id, "a", depth) && Bool(c, n.Id, "b", depth),
        NodeTypes.RackOr => Bool(c, n.Id, "a", depth) || Bool(c, n.Id, "b", depth),
        NodeTypes.RackNot => !Bool(c, n.Id, "a", depth),
        NodeTypes.RackPedalOn => PedalOn(c, n.RackTarget),
        NodeTypes.RackCompare => Compare(Num(c, n.Id, "a", depth), Num(c, n.Id, "b", depth), RackCompareOps.Clean(n.RackOp)),
        _ => false,
    };

    private static double NumOut(Ctx c, NodeConfig n, int depth) => n.Type switch
    {
        NodeTypes.RackNumber => n.RackValue,
        NodeTypes.RackCounter => c.Counters.TryGetValue(n.Id, out var v) ? v : 0,
        _ => 0,
    };

    /// <summary>Whether a pedal is on: a Switch by its state, a Slider above zero, any other pedal when not bypassed.</summary>
    private static bool PedalOn(Ctx c, string? target)
    {
        if (target == null || !c.By.TryGetValue(target, out var p) || !NodeTypes.IsEffect(p.Type)) return false;
        return p.Type switch
        {
            NodeTypes.Switch => p.Fx.Switch.On,
            NodeTypes.Fader => p.Fx.Fader.Level > 0.001,
            _ => !p.Bypass,
        };
    }

    /// <summary>
    /// The values that Rack wires set on pedals: Mute, Bypass and Level. Applied after each chain and on each timer tick.
    /// </summary>
    public static List<PedalSet> PedalValues(GraphConfig g, Dictionary<string, double> counters)
    {
        var c = Make(g, counters);
        var result = new List<PedalSet>();
        var seen = new HashSet<(string, string)>();
        foreach (var l in g.Links)
        {
            if (l.ToPort == null || !c.By.TryGetValue(l.From, out var src) || !NodeTypes.IsRack(src.Type)) continue;
            if (!c.By.TryGetValue(l.To, out var pedal) || NodeTypes.IsRack(pedal.Type)) continue;
            if (NodeTypes.RackOutput(src.Type) != l.FromPort) continue;
            if (!NodeTypes.PedalInputs(pedal.Type).TryGetValue(l.ToPort, out var want) || want != l.FromPort) continue;
            if (!seen.Add((pedal.Id, l.ToPort))) continue; // the first wire into a socket wins
            result.Add(l.FromPort == Ports.Num
                ? new PedalSet(pedal.Id, l.ToPort, NumOut(c, src, 1))
                : new PedalSet(pedal.Id, l.ToPort, BoolOut(c, src, 1) ? 1 : 0));
        }
        return result;
    }

    private static bool Compare(double a, double b, string op) => op switch
    {
        RackCompareOps.Greater => a > b,
        RackCompareOps.Less => a < b,
        RackCompareOps.Equal => Math.Abs(a - b) < 1e-9,
        RackCompareOps.NotEqual => Math.Abs(a - b) >= 1e-9,
        RackCompareOps.AtLeast => a >= b,
        RackCompareOps.AtMost => a <= b,
        _ => false,
    };
}
