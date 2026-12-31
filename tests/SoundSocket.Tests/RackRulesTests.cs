using Microsoft.VisualStudio.TestTools.UnitTesting;
using SoundSocket.Settings;

namespace SoundSocket.Tests;

[TestClass]
public class RackRulesTests
{
    [TestMethod]
    public void Clean_drops_unknown_triggers_and_keeps_good_rules()
    {
        var rules = RackRules.Clean(
        [
            new RackRule { Trigger = "midi-nonsense" },
            new RackRule { Trigger = RackTriggers.Timer, Seconds = 0.1, Name = new string('x', 80) },
        ]);
        Assert.AreEqual(1, rules.Count);
        Assert.AreEqual(RackTriggers.Timer, rules[0].Trigger);
        Assert.AreEqual(0.5, rules[0].Seconds);
        Assert.AreEqual(60, rules[0].Name.Length);
    }

    [TestMethod]
    public void Clean_gives_missing_ids_and_actions_defaults()
    {
        var rules = RackRules.Clean([new RackRule { Id = "", Action = "", Keys = "  " }]);
        Assert.AreEqual(1, rules.Count);
        Assert.IsFalse(string.IsNullOrEmpty(rules[0].Id));
        Assert.IsFalse(string.IsNullOrEmpty(rules[0].Action));
        Assert.IsNull(rules[0].Keys);
    }
}
