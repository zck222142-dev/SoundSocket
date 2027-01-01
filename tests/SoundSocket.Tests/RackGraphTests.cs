using Microsoft.VisualStudio.TestTools.UnitTesting;
using SoundSocket.Settings;

namespace SoundSocket.Tests;

[TestClass]
public class RackGraphTests
{
    private static GraphConfig Graph(params (string id, NodeConfig n)[] nodes) => new()
    {
        Nodes = nodes.Select(x => { x.n.Id = x.id; return x.n; }).ToList(),
    };

    private static LinkConfig Wire(string id, string from, string to, string kind, string socket) =>
        new() { Id = id, From = from, To = to, FromPort = kind, ToPort = socket };

    [TestMethod]
    public void A_key_block_wired_to_a_mute_block_runs_it()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "Ctrl+Alt+M" }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute, RackTarget = "mic" }));
        g.Links.Add(Wire("w1", "t", "a", Ports.Exec, "in"));
        var steps = RackGraph.Run(g, "t", new());
        Assert.AreEqual(1, steps.Count);
        Assert.AreEqual(HotkeyActions.ToggleMute, steps[0].Action);
        Assert.AreEqual("mic", steps[0].Target);
    }

    [TestMethod]
    public void A_gate_passes_the_chain_only_while_its_condition_is_true()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTimer }),
            ("gate", new NodeConfig { Type = NodeTypes.RackGate }),
            ("cond", new NodeConfig { Type = NodeTypes.RackPedalOn, RackTarget = "p" }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute, RackTarget = "mic" }),
            ("p", new NodeConfig { Type = NodeTypes.Fader, Bypass = false }));
        g.Nodes.Single(n => n.Id == "p").Fx.Fader.Level = 0; // a Slider starts at 1 by default, which is on
        g.Links.Add(Wire("w1", "t", "gate", Ports.Exec, "in"));
        g.Links.Add(Wire("w2", "cond", "gate", Ports.Bool, "cond"));
        g.Links.Add(Wire("w3", "gate", "a", Ports.Exec, "in"));

        Assert.AreEqual(0, RackGraph.Run(g, "t", new()).Count); // fader at 0: pedal is off
        g.Nodes.Single(n => n.Id == "p").Fx.Fader.Level = 0.5;
        Assert.AreEqual(1, RackGraph.Run(g, "t", new()).Count);
    }

    [TestMethod]
    public void A_counter_counts_each_exec_and_a_compare_reads_it()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "F1" }),
            ("c", new NodeConfig { Type = NodeTypes.RackCounter }),
            ("n", new NodeConfig { Type = NodeTypes.RackNumber, RackValue = 2 }),
            ("cmp", new NodeConfig { Type = NodeTypes.RackCompare, RackOp = RackCompareOps.AtLeast }),
            ("gate", new NodeConfig { Type = NodeTypes.RackGate }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute, RackTarget = "mic" }));
        g.Links.Add(Wire("w1", "t", "c", Ports.Exec, "inc"));
        g.Links.Add(Wire("w2", "c", "cmp", Ports.Num, "a"));
        g.Links.Add(Wire("w3", "n", "cmp", Ports.Num, "b"));
        g.Links.Add(Wire("w4", "t", "gate", Ports.Exec, "in"));
        g.Links.Add(Wire("w5", "cmp", "gate", Ports.Bool, "cond"));
        g.Links.Add(Wire("w6", "gate", "a", Ports.Exec, "in"));
        var counters = new Dictionary<string, double>();

        Assert.AreEqual(0, RackGraph.Run(g, "t", counters).Count); // count 1: not yet 2
        Assert.AreEqual(1, RackGraph.Run(g, "t", counters).Count); // count 2: passes
        Assert.AreEqual(2.0, counters["c"]);
    }

    [TestMethod]
    public void A_set_slider_block_gives_a_step_with_the_number_from_its_input()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "F2" }),
            ("n", new NodeConfig { Type = NodeTypes.RackNumber, RackValue = 0.25 }),
            ("s", new NodeConfig { Type = NodeTypes.RackSetSlider, RackTarget = "fader" }));
        g.Links.Add(Wire("w1", "t", "s", Ports.Exec, "in"));
        g.Links.Add(Wire("w2", "n", "s", Ports.Num, "value"));
        var steps = RackGraph.Run(g, "t", new());
        Assert.AreEqual(1, steps.Count);
        Assert.IsNull(steps[0].Action);
        Assert.AreEqual(0.25, steps[0].Level);
    }

    [TestMethod]
    public void A_delay_holds_its_chain_back_until_it_is_run_later()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "F4" }),
            ("d", new NodeConfig { Type = NodeTypes.RackDelay, RackSeconds = 2 }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute, RackTarget = "mic" }));
        g.Links.Add(Wire("w1", "t", "d", Ports.Exec, "in"));
        g.Links.Add(Wire("w2", "d", "a", Ports.Exec, "in"));
        var run = RackGraph.RunWithWaits(g, "t", new());
        Assert.AreEqual(0, run.Steps.Count);
        Assert.AreEqual(1, run.Waits.Count);
        Assert.AreEqual(2.0, run.Waits[0].Interval);
        var later = RackGraph.RunWait(g, run.Waits[0], new());
        Assert.AreEqual(1, later.Steps.Count);
        Assert.AreEqual(HotkeyActions.ToggleMute, later.Steps[0].Action);
    }

    [TestMethod]
    public void A_repeat_runs_now_and_queues_the_rest()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "F5" }),
            ("r", new NodeConfig { Type = NodeTypes.RackRepeat, RackSeconds = 1, RackValue = 3 }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute, RackTarget = "mic" }));
        g.Links.Add(Wire("w1", "t", "r", Ports.Exec, "in"));
        g.Links.Add(Wire("w2", "r", "a", Ports.Exec, "in"));
        var run = RackGraph.RunWithWaits(g, "t", new());
        Assert.AreEqual(1, run.Steps.Count); // the first fire
        Assert.AreEqual(1, run.Waits.Count);
        Assert.AreEqual(2, run.Waits[0].Times); // two more to come
        var second = RackGraph.RunWait(g, run.Waits[0], new());
        Assert.AreEqual(1, second.Steps.Count);
        Assert.AreEqual(1, second.Waits.Count);
        Assert.AreEqual(1, second.Waits[0].Times);
    }

    [TestMethod]
    public void Settings_keep_only_wires_whose_kinds_match_their_sockets()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "F3" }),
            ("n", new NodeConfig { Type = NodeTypes.RackNumber }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute }));
        g.Links.Add(Wire("bad", "n", "a", Ports.Num, "in")); // a number can't go into an exec socket
        var clean = SettingsStore.Normalize(new AppSettings { Graph = g });
        Assert.AreEqual(0, clean.Graph.Links.Count);
    }
}
