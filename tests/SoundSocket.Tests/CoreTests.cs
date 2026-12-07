using Microsoft.VisualStudio.TestTools.UnitTesting;
using SoundSocket.Dsp;
using SoundSocket.Engine;
using SoundSocket.Platform;
using SoundSocket.Settings;
using SoundSocket.Update;

namespace SoundSocket.Tests;

[TestClass]
public class RingBufferTests
{
    [TestMethod]
    public void WritesAndReadsAcrossTheWrapPoint()
    {
        var rb = new RingBuffer(8);
        var outBuf = new float[8];
        for (int round = 0; round < 10; round++)
        {
            var data = Enumerable.Range(0, 6).Select(i => (float)(round * 10 + i)).ToArray();
            Assert.AreEqual(6, rb.Write(data));
            Assert.AreEqual(6, rb.Read(outBuf.AsSpan(0, 6)));
            CollectionAssert.AreEqual(data, outBuf[..6]);
        }
    }

    [TestMethod]
    public void DoesNotOverfill()
    {
        var rb = new RingBuffer(8);
        Assert.AreEqual(8, rb.Write(new float[20]));
        Assert.AreEqual(8, rb.Count);
        rb.Skip(4);
        Assert.AreEqual(4, rb.Count);
    }
}

[TestClass]
public class DspTests
{
    [TestMethod]
    public void PeakFilterBoostsAtItsFrequency()
    {
        var f = new Biquad();
        f.Set(EqBandTypes.Peak, 1000, 1, 6);
        Assert.AreEqual(6, Db.FromGain(f.MagnitudeAt(1000)), 0.1);
        Assert.AreEqual(0, Db.FromGain(f.MagnitudeAt(50)), 0.3);
    }

    [TestMethod]
    public void HighPassCutsLowFrequencies()
    {
        var f = new Biquad();
        f.Set(EqBandTypes.HighPass, 100, 0.707, 0);
        Assert.IsTrue(Db.FromGain(f.MagnitudeAt(20)) < -20);
        Assert.AreEqual(0, Db.FromGain(f.MagnitudeAt(5000)), 0.2);
    }

    [TestMethod]
    public void GateSilencesQuietAndPassesLoud()
    {
        var gate = new NoiseGate();
        gate.Update(new GateConfig { Enabled = true, ThresholdDb = -40, AttackMs = 1, HoldMs = 0, ReleaseMs = 5, RangeDb = -80 });

        var quiet = Enumerable.Repeat(0.001f, 48000).ToArray(); // -60 dB
        gate.Process(quiet);
        Assert.IsTrue(Math.Abs(quiet[^1]) < 1e-5);

        var loud = Enumerable.Repeat(0.5f, 48000).ToArray();
        gate.Process(loud);
        Assert.AreEqual(0.5f, loud[^1], 0.01f);
    }

    [TestMethod]
    public void CompressorReducesLoudSignal()
    {
        var c = new Compressor();
        c.Update(new CompressorConfig { ThresholdDb = -20, Ratio = 4, AttackMs = 1, ReleaseMs = 50 });
        var x = Enumerable.Repeat(1f, 48000).ToArray(); // 0 dB: 20 dB over → 15 dB reduction
        c.Process(x);
        Assert.AreEqual(-15, Db.FromGain(x[^1]), 0.5);
    }
}

[TestClass]
public class EngineTests
{
    [TestMethod]
    public void LinkWaitsToFillThenPlays()
    {
        var link = new LinkRt("t");
        var scratch = new float[4096];
        var mix = new float[960];

        link.Buffer.Write(Enumerable.Repeat(0.25f, 960).ToArray());
        link.MixInto(mix, scratch);
        Assert.AreEqual(0f, mix[0]); // not primed yet

        link.Buffer.Write(Enumerable.Repeat(0.25f, 4800).ToArray());
        link.MixInto(mix, scratch);
        Assert.AreEqual(0.25f, mix[0], 1e-6);
    }

    [TestMethod]
    public void TopologyIgnoresVolumeChanges()
    {
        var a = new AppSettings();
        var b = SettingsStore.Clone(a);
        b.Graph.Nodes[0].GainDb = -10;
        b.Graph.Nodes[0].Fx.Gate.Enabled = true;
        Assert.AreEqual(AudioEngine.Topology(a), AudioEngine.Topology(b));

        b.Graph.Links.Add(new LinkConfig { From = "mic", To = "speakers" });
        Assert.AreNotEqual(AudioEngine.Topology(a), AudioEngine.Topology(b));
    }
}

[TestClass]
public class MiscTests
{
    [TestMethod]
    public void WavFileHasCorrectSizes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-test-{Guid.NewGuid():n}.wav");
        try
        {
            using (var w = new WavWriter(path, 48000, 2)) w.Write(new float[960]);
            var bytes = File.ReadAllBytes(path);
            Assert.AreEqual(44 + 960 * 2, bytes.Length);
            Assert.AreEqual(36 + 960 * 2, BitConverter.ToInt32(bytes, 4));
            Assert.AreEqual(960 * 2, BitConverter.ToInt32(bytes, 40));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void ParsesKeyCombos()
    {
        var c = KeyCombo.Parse("Ctrl+Alt+R")!.Value;
        Assert.IsTrue(c.Ctrl && c.Alt && !c.Shift);
        Assert.AreEqual((uint)'R', c.VirtualKey);
        Assert.AreEqual(0x70u + 11, KeyCombo.Parse("Shift+F12")!.Value.VirtualKey);
        Assert.AreEqual(0x65u, KeyCombo.Parse("Ctrl+Num5")!.Value.VirtualKey);
        Assert.IsNull(KeyCombo.Parse("Ctrl+Alt"));
        Assert.IsNull(KeyCombo.Parse("Ctrl+A+B"));
    }

    [TestMethod]
    public void ParsesVersions()
    {
        Assert.AreEqual(new Version(1, 2, 3), Updater.ParseVersion("v1.2.3"));
        Assert.AreEqual(new Version(0, 1, 0), Updater.ParseVersion("0.1.0+abc123"));
        Assert.AreEqual(new Version(2, 0, 0), Updater.ParseVersion("2.0"));
        Assert.IsNull(Updater.ParseVersion("latest"));
    }

    [TestMethod]
    public void NormalizeDropsBadLinks()
    {
        var s = new AppSettings();
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "speakers" });
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "speakers" }); // duplicate
        s.Graph.Links.Add(new LinkConfig { From = "speakers", To = "mic" }); // wrong way
        s.Graph.Links.Add(new LinkConfig { From = "ghost", To = "speakers" }); // missing node
        SettingsStore.Normalize(s);
        Assert.AreEqual(1, s.Graph.Links.Count);
    }

    [TestMethod]
    public void SettingsSaveAndLoad()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-test-{Guid.NewGuid():n}.json");
        try
        {
            var store = new SettingsStore(path);
            var s = new AppSettings { AutoStart = true };
            s.Graph.Nodes[0].Fx.Eq.Bands[2].GainDb = 4.5;
            store.Save(s);
            var back = store.Load();
            Assert.IsTrue(back.AutoStart);
            Assert.AreEqual(4.5, back.Graph.Nodes[0].Fx.Eq.Bands[2].GainDb);
        }
        finally { File.Delete(path); }
    }
}
