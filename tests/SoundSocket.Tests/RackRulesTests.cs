using Microsoft.VisualStudio.TestTools.UnitTesting;
using SoundSocket.Settings;

namespace SoundSocket.Tests;

[TestClass]
public class RackRulesTests
{
    private static GraphConfig Graph(params (string id, NodeConfig n)[] nodes) => new()
    {
        Nodes = nodes.Select(x => { x.n.Id = x.id; return x.n; }).ToList(),
    };

    private static LinkConfig Wire(string id, string from, string to) =>
        new() { Id = id, From = from, To = to, FromPort = Ports.Rack, ToPort = Ports.Rack };

    [TestMethod]
    public void A_hotkey_block_wired_to_an_action_block_makes_one_rule()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTrigger, RackTrigger = RackTriggers.Hotkey, RackKeys = "Ctrl+Alt+M" }),
            ("a", new NodeConfig { Type = NodeTypes.RackAction, Name = "Mute mic", RackAction = HotkeyActions.ToggleMute, RackTarget = "mic" }));
        g.Links.Add(Wire("w1", "t", "a"));
        var rules = RackRules.FromGraph(g);
        Assert.AreEqual(1, rules.Count);
        Assert.AreEqual("w1", rules[0].Id);
        Assert.AreEqual("Ctrl+Alt+M", rules[0].Keys);
        Assert.AreEqual("mic", rules[0].Target);
    }

    [TestMethod]
    public void A_hotkey_block_without_keys_makes_no_rule()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTrigger, RackTrigger = RackTriggers.Hotkey }),
            ("a", new NodeConfig { Type = NodeTypes.RackAction, RackAction = HotkeyActions.Record }));
        g.Links.Add(Wire("w1", "t", "a"));
        Assert.AreEqual(0, RackRules.FromGraph(g).Count);
    }

    [TestMethod]
    public void Wires_that_are_not_rack_wires_make_no_rule()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTrigger, RackTrigger = RackTriggers.Timer }),
            ("a", new NodeConfig { Type = NodeTypes.RackAction, RackAction = HotkeyActions.Record }),
            ("mic", new NodeConfig { Type = NodeTypes.Input }));
        g.Links.Add(new LinkConfig { Id = "audio", From = "t", To = "a" }); // no rack sockets
        g.Links.Add(new LinkConfig { Id = "mic-wire", From = "mic", To = "a", FromPort = Ports.Rack, ToPort = Ports.Rack });
        Assert.AreEqual(0, RackRules.FromGraph(g).Count);
    }

    [TestMethod]
    public void Timer_intervals_are_kept_in_range()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTrigger, RackTrigger = RackTriggers.Timer, RackSeconds = 0.1 }),
            ("a", new NodeConfig { Type = NodeTypes.RackAction, RackAction = HotkeyActions.ToggleMute }));
        g.Links.Add(Wire("w1", "t", "a"));
        Assert.AreEqual(0.5, RackRules.FromGraph(g)[0].Seconds);
    }
}
