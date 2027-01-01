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
    public void A_key_block_wired_to_a_mute_block_makes_one_rule()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey, RackKeys = "Ctrl+Alt+M" }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute, Name = "Mute mic", RackTarget = "mic" }));
        g.Links.Add(Wire("w1", "t", "a"));
        var rules = RackRules.FromGraph(g);
        Assert.AreEqual(1, rules.Count);
        Assert.AreEqual("w1", rules[0].Id);
        Assert.AreEqual("Ctrl+Alt+M", rules[0].Keys);
        Assert.AreEqual(HotkeyActions.ToggleMute, rules[0].Action);
        Assert.AreEqual("mic", rules[0].Target);
    }

    [TestMethod]
    public void A_key_block_without_keys_makes_no_rule()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackKey }),
            ("a", new NodeConfig { Type = NodeTypes.RackRecord }));
        g.Links.Add(Wire("w1", "t", "a"));
        Assert.AreEqual(0, RackRules.FromGraph(g).Count);
    }

    [TestMethod]
    public void Wires_that_are_not_rack_wires_make_no_rule()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTimer }),
            ("a", new NodeConfig { Type = NodeTypes.RackRecord }),
            ("mic", new NodeConfig { Type = NodeTypes.Input }));
        g.Links.Add(new LinkConfig { Id = "audio", From = "t", To = "a" }); // no rack sockets
        g.Links.Add(new LinkConfig { Id = "mic-wire", From = "mic", To = "a", FromPort = Ports.Rack, ToPort = Ports.Rack });
        Assert.AreEqual(0, RackRules.FromGraph(g).Count);
    }

    [TestMethod]
    public void Timer_intervals_are_kept_in_range()
    {
        var g = Graph(
            ("t", new NodeConfig { Type = NodeTypes.RackTimer, RackSeconds = 0.1 }),
            ("a", new NodeConfig { Type = NodeTypes.RackMute }));
        g.Links.Add(Wire("w1", "t", "a"));
        Assert.AreEqual(0.5, RackRules.FromGraph(g)[0].Seconds);
    }
}
