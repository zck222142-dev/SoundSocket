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
public class PedalTests
{
    private static NodeConfig N(string id, string type) => new() { Id = id, Type = type, Name = id };

    [TestMethod]
    public void LimiterNeverGoesAboveCeiling()
    {
        var l = new Limiter();
        l.Update(new LimiterConfig { CeilingDb = -6, ReleaseMs = 50 });
        var x = Enumerable.Range(0, 4800).Select(i => (float)Math.Sin(i * 0.05) * 1.5f).ToArray();
        l.Process(x);
        Assert.IsTrue(x.Max(Math.Abs) <= Db.ToGain(-6) + 1e-4);
    }

    [TestMethod]
    public void InlinePedalChainProcessesAndBypasses()
    {
        // source → limiter pedal → (buffer) — check the pedal changes audio, and bypass doesn't
        var pedal = new EffectRt(N("lim", NodeTypes.Limiter));
        pedal.Pedal.Update(new FxConfig { Limiter = new LimiterConfig { CeilingDb = -12 } });
        var outLink = new LinkRt("out");
        pedal.Outputs = [outLink];
        var edge = new InlineEdge("in", pedal);

        edge.Push(Enumerable.Repeat(0.9f, 960).ToArray());
        var got = new float[960];
        outLink.Buffer.Read(got);
        Assert.IsTrue(got[^1] <= Db.ToGain(-12) + 1e-4);

        pedal.Bypass = true;
        edge.Push(Enumerable.Repeat(0.9f, 960).ToArray());
        outLink.Buffer.Read(got);
        Assert.AreEqual(0.9f, got[^1], 1e-6);
    }

    [TestMethod]
    public void LoopsAreRemoved()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(N("g", NodeTypes.Gate));
        s.Graph.Nodes.Add(N("e", NodeTypes.Eq));
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "g" });
        s.Graph.Links.Add(new LinkConfig { From = "g", To = "e" });
        s.Graph.Links.Add(new LinkConfig { From = "e", To = "g" }); // loop back
        s.Graph.Links.Add(new LinkConfig { From = "e", To = "speakers" });
        SettingsStore.Normalize(s);
        Assert.AreEqual(3, s.Graph.Links.Count);
        Assert.IsFalse(s.Graph.Links.Any(l => l.From == "e" && l.To == "g"));
    }

    [TestMethod]
    public void OldBuiltInEffectsBecomePedals()
    {
        var s = new AppSettings();
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "speakers" });
        var mic = s.Graph.Nodes.First(n => n.Id == "mic");
        mic.Fx.Gate.Enabled = true;
        mic.Fx.Compressor.Enabled = true;
        SettingsStore.Normalize(s);

        var gate = s.Graph.Nodes.Single(n => n.Type == NodeTypes.Gate);
        var comp = s.Graph.Nodes.Single(n => n.Type == NodeTypes.Compressor);
        Assert.IsTrue(s.Graph.Links.Any(l => l.From == "mic" && l.To == gate.Id));
        Assert.IsTrue(s.Graph.Links.Any(l => l.From == gate.Id && l.To == comp.Id));
        Assert.IsTrue(s.Graph.Links.Any(l => l.From == comp.Id && l.To == "speakers"));
        Assert.IsFalse(s.Graph.Links.Any(l => l.From == "mic" && l.To == "speakers"));
        Assert.IsFalse(mic.Fx.Gate.Enabled);
    }

    [TestMethod]
    public void BendPointsAreTidied()
    {
        var s = new AppSettings();
        s.Graph.Points.Add(new BendPoint { Id = "p1", X = 100, Y = 100 });
        s.Graph.Points.Add(new BendPoint { Id = "p1", X = 5, Y = 5 });      // duplicate id
        s.Graph.Points.Add(new BendPoint { Id = "p2", X = 200, Y = 100 });
        s.Graph.Points.Add(new BendPoint { Id = "lonely", X = 0, Y = 0 });  // no wire uses it
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "speakers", Via = ["p1", "p1", "gone", "p2"] });
        SettingsStore.Normalize(s);
        CollectionAssert.AreEqual(new[] { "p1", "p2" }, s.Graph.Links[0].Via);
        CollectionAssert.AreEquivalent(new[] { "p1", "p2" }, s.Graph.Points.Select(p => p.Id).ToList());
        Assert.AreEqual(100, s.Graph.Points.First(p => p.Id == "p1").X);
    }

    [TestMethod]
    public void BendPointsDontRestartTheEngine()
    {
        var s = new AppSettings();
        s.Graph.Links.Add(new LinkConfig { Id = "w", From = "mic", To = "speakers" });
        var before = AudioEngine.Topology(s);
        s.Graph.Points.Add(new BendPoint { Id = "p1", X = 50, Y = 60 });
        s.Graph.Links[0].Via = ["p1"];
        Assert.AreEqual(before, AudioEngine.Topology(s));
    }

    [TestMethod]
    public void MixingPedalTakesTwoInputs()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(N("mic2", NodeTypes.Input));
        s.Graph.Nodes.Add(N("comp", NodeTypes.Compressor));
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "comp" });
        s.Graph.Links.Add(new LinkConfig { From = "mic2", To = "comp" });
        s.Graph.Links.Add(new LinkConfig { From = "comp", To = "speakers" });
        SettingsStore.Normalize(s);
        Assert.AreEqual(3, s.Graph.Links.Count);
    }
}

[TestClass]
public class NewPedalTests
{
    private static double Rms(ReadOnlySpan<float> x)
    {
        double sum = 0;
        foreach (var v in x) sum += v * v;
        return 20 * Math.Log10(Math.Sqrt(sum / Math.Max(1, x.Length)) + 1e-12);
    }

    [TestMethod]
    public void FftRoundTrip()
    {
        var rng = new Random(3);
        var re = Enumerable.Range(0, 512).Select(_ => rng.NextDouble() - 0.5).ToArray();
        var orig = (double[])re.Clone();
        var im = new double[512];
        Fft.Transform(re, im, false);
        Fft.Transform(re, im, true);
        for (int i = 0; i < 512; i++) Assert.AreEqual(orig[i], re[i], 1e-9);
    }

    [TestMethod]
    public void NoiseSuppressorTurnsDownHissButKeepsVoice()
    {
        var rng = new Random(1);
        int n = 48000 * 4;
        var noisy = new float[n * 2];
        var tone = new float[n * 2];
        for (int i = 0; i < n; i++)
        {
            double t = i / 48000.0;
            // Gaussian-ish hiss around -40 dB, and a "voice" tone that starts at 2 s
            double hiss = (rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 1.5) * 0.02;
            double v = t > 2 ? 0.1 * Math.Sin(2 * Math.PI * 440 * t) : 0;
            noisy[2 * i] = noisy[2 * i + 1] = (float)(hiss + v);
            tone[2 * i] = tone[2 * i + 1] = (float)v;
        }
        double hissIn = Rms(noisy.AsSpan(48000 * 2, 48000 * 2));
        var ns = new NoiseSuppressor();
        ns.Process(noisy);
        double hissOut = Rms(noisy.AsSpan(48000 * 2 + NoiseSuppressor.Latency * 2, 48000 * 2));
        Assert.IsTrue(hissOut < hissIn - 6, $"hiss {hissIn:F1} -> {hissOut:F1} dB");

        double voiceIn = Rms(tone.AsSpan(48000 * 6, 48000 * 2 - NoiseSuppressor.Latency * 2));
        double voiceOut = Rms(noisy.AsSpan(48000 * 6 + NoiseSuppressor.Latency * 2, 48000 * 2 - NoiseSuppressor.Latency * 2));
        Assert.AreEqual(voiceIn, voiceOut, 1.0, "voice level should be kept");
    }

    [TestMethod]
    public void DuckerLowersMainWhileTriggerIsLoud()
    {
        var d = new Ducker();
        d.Update(new DuckerConfig { ThresholdDb = -40, AmountDb = -20, AttackMs = 5, HoldMs = 0, ReleaseMs = 50 });
        var music = Enumerable.Repeat(0.5f, 9600).ToArray();
        d.SetSidechain(Enumerable.Repeat(0.3f, 9600).ToArray()); // talking
        d.Process(music);
        Assert.AreEqual(0.05f, music[^1], 0.005f);

        var music2 = Enumerable.Repeat(0.5f, 48000).ToArray();
        d.SetSidechain(new float[48000]); // quiet
        d.Process(music2);
        Assert.AreEqual(0.5f, music2[^1], 0.01f);
    }

    [TestMethod]
    public void StereoToolModes()
    {
        var st = new StereoTool();
        float[] Run(string mode) { st.Update(new StereoConfig { Mode = mode }); var x = new[] { 1f, 0f }; st.Process(x); return x; }
        CollectionAssert.AreEqual(new[] { 0.5f, 0.5f }, Run(StereoModes.Mono));
        CollectionAssert.AreEqual(new[] { 1f, 1f }, Run(StereoModes.LeftOnly));
        CollectionAssert.AreEqual(new[] { 0f, 1f }, Run(StereoModes.Swap));
        st.Update(new StereoConfig { Pan = -1 });
        var p = new[] { 1f, 1f }; st.Process(p);
        CollectionAssert.AreEqual(new[] { 1f, 0f }, p);
    }

    [TestMethod]
    public void DelayEchoesAfterTheSetTime()
    {
        var d = new Delay();
        d.Update(new DelayConfig { TimeMs = 10, Feedback = 0, Mix = 0.5 }); // 480 samples
        var x = new float[2000];
        x[0] = x[1] = 1f; // a click
        d.Process(x);
        Assert.AreEqual(1f, x[0]);
        Assert.AreEqual(0.5f, x[480 * 2], 1e-6);
        Assert.AreEqual(0f, x[100 * 2]);

        d.Update(new DelayConfig { TimeMs = 10, DelayOnly = true });
        var y = new float[2000];
        y[0] = 1f;
        d.Process(y);
        Assert.AreEqual(0f, y[0]);
    }

    [TestMethod]
    public void TriggerSocketOnlyOnDucker()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "duck", Type = NodeTypes.Ducker });
        s.Graph.Nodes.Add(new NodeConfig { Id = "music", Type = NodeTypes.Loopback });
        s.Graph.Links.Add(new LinkConfig { From = "music", To = "duck" });
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "duck", ToPort = Ports.Side });
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "speakers", ToPort = Ports.Side }); // not a ducker
        SettingsStore.Normalize(s);
        Assert.AreEqual(Ports.Side, s.Graph.Links.Single(l => l.To == "duck" && l.From == "mic").ToPort);
        Assert.IsNull(s.Graph.Links.Single(l => l.To == "speakers").ToPort);
    }
}

[TestClass]
public class MicPluginTests
{
    [TestMethod]
    public void ResamplerKeepsLengthRatioAndPassesThrough()
    {
        var same = new StereoResampler(48000, 48000);
        var x = Enumerable.Range(0, 960).Select(i => (float)i).ToArray();
        Assert.AreEqual(960, same.Process(x).Length);

        var up = new StereoResampler(44100, 48000);
        int total = 0;
        for (int b = 0; b < 100; b++) total += up.Process(new float[441 * 2]).Length / 2; // 1 second
        Assert.AreEqual(48000, total, 2);
    }

    [TestMethod]
    public void ResamplerIsSmoothAcrossBlocks()
    {
        // A slow ramp should stay a ramp (no jumps at block edges).
        var r = new StereoResampler(44100, 48000);
        var outAll = new List<float>();
        float v = 0;
        for (int b = 0; b < 20; b++)
        {
            var block = new float[100 * 2];
            for (int i = 0; i < 100; i++) { block[i * 2] = block[i * 2 + 1] = v; v += 0.001f; }
            outAll.AddRange(r.Process(block).ToArray().Where((_, i) => i % 2 == 0));
        }
        for (int i = 2; i < outAll.Count; i++)
            Assert.IsTrue(Math.Abs(outAll[i] - outAll[i - 1]) < 0.0015f, $"jump at {i}");
    }

    [TestMethod]
    public void EndpointGuidFromDeviceId()
    {
#pragma warning disable CA1416 // pure string helper, fine on any OS
        Assert.AreEqual("{a1b2c3d4-0000-1111-2222-333344445555}",
            SoundSocket.Audio.Windows.MicPlugin.EndpointGuid("{0.0.1.00000000}.{A1B2C3D4-0000-1111-2222-333344445555}"));
#pragma warning restore CA1416
    }

    [TestMethod]
    public void MicSendIsADestination()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "dm", Type = NodeTypes.MicSend });
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "dm" });
        s.Graph.Links.Add(new LinkConfig { From = "dm", To = "speakers" }); // can't come out of it
        SettingsStore.Normalize(s);
        Assert.AreEqual(1, s.Graph.Links.Count);
    }
}

[TestClass]
public class MorePedalTests
{
    private static float[] Sine(double hz, double amp, int frames)
    {
        var x = new float[frames * 2];
        for (int i = 0; i < frames; i++) x[2 * i] = x[2 * i + 1] = (float)(amp * Math.Sin(2 * Math.PI * hz * i / 48000));
        return x;
    }
    private static double RmsDb(ReadOnlySpan<float> x)
    {
        double s = 0; foreach (var v in x) s += v * v;
        return 10 * Math.Log10(s / Math.Max(1, x.Length) + 1e-20);
    }

    [TestMethod]
    public void ReverbLeavesATail()
    {
        var r = new Reverb();
        r.Update(new ReverbConfig { RoomSize = 0.8, Mix = 0.5 });
        var x = new float[48000 * 2];
        x[0] = x[1] = 1f;
        r.Process(x);
        Assert.IsTrue(RmsDb(x.AsSpan(48000 / 5 * 2, 48000 / 5 * 2)) > -80, "tail after 200 ms");
        Assert.IsTrue(x.All(float.IsFinite));
    }

    [TestMethod]
    public void DeEsserTurnsDownSssButNotVoice()
    {
        var d = new DeEsser();
        d.Update(new DeEsserConfig { FreqHz = 6000, ThresholdDb = -30, AmountDb = -12 });
        var sss = Sine(9000, 0.3, 24000);
        double before = RmsDb(sss);
        d.Process(sss);
        Assert.IsTrue(RmsDb(sss.AsSpan(24000)) < before - 4);

        var d2 = new DeEsser();
        d2.Update(new DeEsserConfig { FreqHz = 6000, ThresholdDb = -30, AmountDb = -12 });
        var voice = Sine(300, 0.3, 24000);
        before = RmsDb(voice);
        d2.Process(voice);
        Assert.AreEqual(before, RmsDb(voice.AsSpan(24000)), 0.5);
    }

    [TestMethod]
    public void PitchShifterMovesThePitch()
    {
        var p = new PitchShifter();
        p.Update(new PitchConfig { Semitones = 12 });
        var x = Sine(440, 0.5, 48000);
        p.Process(x);
        int crossings = 0;
        for (int i = 4800; i + 1 < 48000; i++) if (x[2 * i] < 0 && x[2 * (i + 1)] >= 0) crossings++;
        double hz = crossings / (43200 / 48000.0);
        Assert.AreEqual(880, hz, 880 * 0.06, $"got {hz:F0} Hz");
    }

    [TestMethod]
    public void LevelerBoostsQuietAudio()
    {
        var l = new Leveler();
        l.Update(new LevelerConfig { TargetDb = -18, MaxBoostDb = 12, SpeedMs = 300 });
        var x = Sine(300, 0.02, 48000 * 4); // about -37 dB
        double before = RmsDb(x);
        l.Process(x);
        Assert.IsTrue(RmsDb(x.AsSpan(48000 * 6)) > before + 9);
    }

    [TestMethod]
    public void ModulationModesStayFinite()
    {
        foreach (var mode in new[] { ModulationModes.Chorus, ModulationModes.Flanger, ModulationModes.Phaser })
        {
            var m = new Modulation();
            m.Update(new ModulationConfig { Mode = mode, Depth = 1, Feedback = 0.9, Mix = 1 });
            var x = Sine(440, 0.5, 48000);
            m.Process(x);
            Assert.IsTrue(x.All(float.IsFinite) && x.Max(Math.Abs) < 4, mode);
            Assert.IsTrue(RmsDb(x) > -40, mode);
        }
    }

    [TestMethod]
    public void DistortionShapesTheSound()
    {
        var d = new Distortion();
        d.Update(new DistortionConfig { Mode = DistortionModes.Overdrive, DriveDb = 30, LevelDb = -6, ToneHz = 20000, Mix = 1 });
        var x = Sine(200, 0.9, 4800);
        d.Process(x);
        Assert.IsTrue(x.Max(Math.Abs) < 0.6f); // tanh ≤ 1, times -6 dB

        var b = new Distortion();
        b.Update(new DistortionConfig { Mode = DistortionModes.Bitcrush, Bits = 3, Downsample = 1, LevelDb = 0, Mix = 1 });
        var y = Sine(200, 0.9, 4800);
        b.Process(y);
        Assert.IsTrue(y.Distinct().Count() <= 7, "3 bits = only a few levels");
    }

    [TestMethod]
    public void GainPedalScales()
    {
        var g = new GainPedal();
        g.Update(new GainConfig { GainDb = -6.0206 });
        var x = new[] { 1f, -1f };
        g.Process(x);
        Assert.AreEqual(0.5f, x[0], 1e-3);
        g.Update(new GainConfig { InvertPhase = true });
        g.Process(x);
        Assert.AreEqual(-0.5f, x[0], 1e-3);
    }

    [TestMethod]
    public void SpectrumFindsTheTone()
    {
        var s = new SpectrumTap();
        s.Process(Sine(1000, 0.5, SpectrumTap.Size));
        var bands = s.Read();
        int loud = Array.IndexOf(bands, bands.Max());
        double lo = Math.Log(30), hi = Math.Log(18000);
        double f1 = Math.Exp(lo + (hi - lo) * loud / SpectrumTap.Bands), f2 = Math.Exp(lo + (hi - lo) * (loud + 1) / SpectrumTap.Bands);
        Assert.IsTrue(f1 <= 1000 && 1000 <= f2 * 1.05, $"loudest band {f1:F0}-{f2:F0} Hz");
    }
}

[TestClass]
public class CanvasTests
{
    [TestMethod]
    public void NotesAndPaintNeverRestartTheAudio()
    {
        var a = new AppSettings();
        var b = SettingsStore.Clone(a);
        b.Graph.Nodes.Add(new NodeConfig { Id = "n1", Type = NodeTypes.Note, Text = "remember to unmute" });
        b.Graph.Nodes[0].Color = "#e53e3e";
        Assert.AreEqual(AudioEngine.Topology(a), AudioEngine.Topology(b));
    }

    [TestMethod]
    public void NotesCantBeWired()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "n1", Type = NodeTypes.Note });
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "n1" });
        s.Graph.Links.Add(new LinkConfig { From = "n1", To = "speakers" });
        SettingsStore.Normalize(s);
        Assert.AreEqual(0, s.Graph.Links.Count);
    }
}

[TestClass]
public class SwitchFaderTests
{
    [TestMethod]
    public void SwitchFadesOutAndBackWithoutJumps()
    {
        var g = new SmoothGain();
        g.UpdateSwitch(new SwitchConfig { On = false, FadeMs = 15 });
        var x = Enumerable.Repeat(0.5f, 4800).ToArray(); // 50 ms
        g.Process(x);
        Assert.AreEqual(0f, x[^1], 1e-4f, "silent after the fade");
        for (int i = 2; i < x.Length; i += 2) Assert.IsTrue(Math.Abs(x[i] - x[i - 2]) < 0.05f, "no sudden jump (click)");

        g.UpdateSwitch(new SwitchConfig { On = true, FadeMs = 15 });
        var y = Enumerable.Repeat(0.5f, 4800).ToArray();
        g.Process(y);
        Assert.AreEqual(0.5f, y[^1], 1e-4f, "back to full");
    }

    [TestMethod]
    public void FaderHalfWayIsQuieterThanHalfVolume()
    {
        var g = new SmoothGain();
        g.UpdateFader(new FaderConfig { Level = 0.5, GlideMs = 10 });
        var x = Enumerable.Repeat(1f, 9600).ToArray();
        g.Process(x);
        Assert.AreEqual(0.25f, x[^1], 1e-3f); // squared curve: 50% fader ≈ -12 dB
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

[TestClass]
public class BigUpdateTests
{
    private static byte[] Wav(short[] interleaved, int channels, int rate = 48000)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataLen = interleaved.Length * 2;
        w.Write("RIFF"u8.ToArray()); w.Write(36 + dataLen); w.Write("WAVE"u8.ToArray());
        w.Write("fmt "u8.ToArray()); w.Write(16); w.Write((short)1); w.Write((short)channels);
        w.Write(rate); w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write("data"u8.ToArray()); w.Write(dataLen);
        foreach (var v in interleaved) w.Write(v);
        w.Flush();
        return ms.ToArray();
    }

    [TestMethod]
    public void ScenesPutSettingsBack()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "sw", Type = NodeTypes.Switch });
        s.Graph.Links.Add(new LinkConfig { Id = "w", From = "mic", To = "speakers", GainDb = -3 });
        SettingsStore.Normalize(s);
        var mic = s.Graph.Nodes.First(n => n.Id == "mic");
        mic.GainDb = -6;
        var scene = SceneConfig.Capture("Gaming", s.Graph);

        mic.GainDb = 0; mic.Muted = true;
        s.Graph.Nodes.First(n => n.Id == "sw").Fx.Switch.On = false;
        s.Graph.Links[0].GainDb = 0; s.Graph.Links[0].Muted = true;
        s.Graph.Nodes.Add(new NodeConfig { Id = "later", Type = NodeTypes.Gain, GainDb = 5 });

        scene.ApplyTo(s.Graph);
        Assert.AreEqual(-6, mic.GainDb);
        Assert.IsFalse(mic.Muted);
        Assert.IsTrue(s.Graph.Nodes.First(n => n.Id == "sw").Fx.Switch.On);
        Assert.AreEqual(-3, s.Graph.Links[0].GainDb);
        Assert.IsFalse(s.Graph.Links[0].Muted);
        Assert.AreEqual(5, s.Graph.Nodes.First(n => n.Id == "later").GainDb); // added after the scene: untouched
    }

    [TestMethod]
    public void SoundFilesDecode()
    {
        var mono = SoundStore.Decode(Wav([16384, -16384, 0], 1));
        CollectionAssert.AreEqual(new[] { 0.5f, 0.5f, -0.5f, -0.5f, 0f, 0f }, mono);
        var stereo = SoundStore.Decode(Wav([16384, 0, 0, -16384], 2));
        CollectionAssert.AreEqual(new[] { 0.5f, 0f, 0f, -0.5f }, stereo);
        Assert.ThrowsException<InvalidOperationException>(() => SoundStore.Decode(Wav([1, 2], 1, 44100)));
        Assert.ThrowsException<InvalidOperationException>(() => SoundStore.Decode([1, 2, 3]));
    }

    [TestMethod]
    public void GroupBoxesAreDecorations()
    {
        var a = new AppSettings();
        var b = SettingsStore.Clone(a);
        b.Graph.Nodes.Add(new NodeConfig { Id = "g", Type = NodeTypes.Group, Width = 400, Height = 200 });
        Assert.AreEqual(AudioEngine.Topology(a), AudioEngine.Topology(b));
        b.Graph.Links.Add(new LinkConfig { From = "mic", To = "g" });
        SettingsStore.Normalize(b);
        Assert.AreEqual(0, b.Graph.Links.Count);
    }

    [TestMethod]
    public void SoundboardIsASource()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "sb", Type = NodeTypes.Soundboard });
        s.Graph.Links.Add(new LinkConfig { From = "sb", To = "speakers" });
        s.Graph.Links.Add(new LinkConfig { From = "mic", To = "sb" }); // nothing goes into a soundboard
        SettingsStore.Normalize(s);
        Assert.IsNotNull(s.Graph.Nodes.First(n => n.Id == "sb").Clips);
        Assert.AreEqual(1, s.Graph.Links.Count);
        Assert.AreEqual("sb", s.Graph.Links[0].From);
    }

    [TestMethod]
    public void PushToTalkKeysAreHeld()
    {
        Assert.IsTrue(HotkeyServiceFactory.IsHold(new HotkeyBinding { Action = HotkeyActions.PushToTalk }));
        Assert.IsTrue(HotkeyServiceFactory.IsHold(new HotkeyBinding { Action = HotkeyActions.PushToMute }));
        Assert.IsFalse(HotkeyServiceFactory.IsHold(new HotkeyBinding { Action = HotkeyActions.ToggleSwitch }));
    }
}

[TestClass]
public class AppCaptureTests
{
    [TestMethod]
    public void FindsTheTopProcessOfAnApp()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var me = System.Diagnostics.Process.GetCurrentProcess();
        var pid = SoundSocket.Audio.Windows.ProcessLoopbackStream.FindProcess(me.ProcessName);
        Assert.IsNotNull(pid);
        Assert.IsNull(SoundSocket.Audio.Windows.ProcessLoopbackStream.FindProcess("no-such-app-" + Guid.NewGuid().ToString("n")));
        var parents = SoundSocket.Audio.Windows.ProcessTree.Parents();
        Assert.IsTrue(parents.ContainsKey(me.Id));
    }
}

[TestClass]
public class ExpertModeTests
{
    // Stereo sine; left and right amplitudes can differ.
    private static float[] Tone(double hz, double ampL, double ampR, int frames = 48000)
    {
        var x = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            double s = Math.Sin(2 * Math.PI * hz * i / 48000.0);
            x[i * 2] = (float)(s * ampL);
            x[i * 2 + 1] = (float)(s * ampR);
        }
        return x;
    }

    private static double ChannelDb(float[] x, int ch, int skipFrames = 12000)
    {
        double sum = 0; int n = 0;
        for (int i = skipFrames * 2 + ch; i < x.Length; i += 2) { sum += x[i] * x[i]; n++; }
        return Db.FromGain(Math.Sqrt(sum / n) * Math.Sqrt(2)); // sine peak level
    }

    private static Equalizer Eq(bool expert, params EqBand[] bands)
    {
        var eq = new Equalizer();
        eq.Update(new EqConfig { Expert = expert, Bands = bands.ToList() });
        return eq;
    }

    [TestMethod]
    public void SteeperCutsCutMore()
    {
        double At(int slope)
        {
            var x = Tone(100, 0.5, 0.5);
            Eq(true, new EqBand { Type = EqBandTypes.HighPass, Freq = 200, Q = 0.707, Slope = slope }).Process(x);
            return ChannelDb(x, 0) - Db.FromGain(0.5);
        }
        double s6 = At(6), s12 = At(12), s24 = At(24), s48 = At(48);
        // One octave below the cut: about -7, -12, -24, -48 dB (Butterworth).
        Assert.AreEqual(-7, s6, 1.5);
        Assert.AreEqual(-12.3, s12, 1.5);
        Assert.AreEqual(-24, s24, 2);
        Assert.IsTrue(s48 < -42, $"48 dB/oct gave {s48:F1}");
        // Above the cut nothing changes.
        var hi = Tone(2000, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.HighPass, Freq = 200, Q = 0.707, Slope = 48 }).Process(hi);
        Assert.AreEqual(Db.FromGain(0.5), ChannelDb(hi, 0), 0.3);
    }

    [TestMethod]
    public void BasicModeIgnoresExpertSettings()
    {
        var x = Tone(100, 0.5, 0.5);
        Eq(false, new EqBand { Type = EqBandTypes.HighPass, Freq = 200, Q = 0.707, Slope = 48, Channel = EqChannels.Left }).Process(x);
        Assert.AreEqual(-12.3, ChannelDb(x, 0) - Db.FromGain(0.5), 1.5); // plain 12 dB/oct
        Assert.AreEqual(ChannelDb(x, 0), ChannelDb(x, 1), 0.1);          // both channels
    }

    [TestMethod]
    public void NotchRemovesOneFrequency()
    {
        var hum = Tone(3000, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.Notch, Freq = 3000, Q = 30 }).Process(hum);
        Assert.IsTrue(ChannelDb(hum, 0) < -30);
        var voice = Tone(2000, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.Notch, Freq = 3000, Q = 30 }).Process(voice);
        Assert.AreEqual(Db.FromGain(0.5), ChannelDb(voice, 0), 0.3);
    }

    [TestMethod]
    public void BandsCanChangeOneChannelOrMidSide()
    {
        var x = Tone(1000, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.Peak, Freq = 1000, Q = 1, GainDb = 6, Channel = EqChannels.Left }).Process(x);
        Assert.AreEqual(Db.FromGain(0.5) + 6, ChannelDb(x, 0), 0.3);
        Assert.AreEqual(Db.FromGain(0.5), ChannelDb(x, 1), 0.1);

        // Same sound in both ears = all "mid": a side band does nothing, a mid band boosts both.
        var side = Tone(1000, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.Peak, Freq = 1000, Q = 1, GainDb = 6, Channel = EqChannels.Side }).Process(side);
        Assert.AreEqual(Db.FromGain(0.5), ChannelDb(side, 0), 0.1);
        var mid = Tone(1000, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.Peak, Freq = 1000, Q = 1, GainDb = 6, Channel = EqChannels.Mid }).Process(mid);
        Assert.AreEqual(Db.FromGain(0.5) + 6, ChannelDb(mid, 1), 0.3);
    }

    [TestMethod]
    public void DynamicBandOnlyActsWhenLoud()
    {
        EqBand Band() => new() { Type = EqBandTypes.Peak, Freq = 3000, Q = 2, GainDb = -12, Dynamic = true, ThresholdDb = -30, AttackMs = 5, ReleaseMs = 50 };
        var quiet = Tone(3000, 0.005, 0.005); // -46 dB: under the threshold
        Eq(true, Band()).Process(quiet);
        Assert.AreEqual(Db.FromGain(0.005), ChannelDb(quiet, 0), 0.5);
        var loud = Tone(3000, 0.5, 0.5);      // -6 dB: way over → full -12 dB
        Eq(true, Band()).Process(loud);
        Assert.AreEqual(Db.FromGain(0.5) - 12, ChannelDb(loud, 0), 1);
    }

    [TestMethod]
    public void SoloPlaysOnlyThatBand()
    {
        var low = Tone(100, 0.5, 0.5);
        Eq(true, new EqBand { Type = EqBandTypes.Peak, Freq = 3000, Q = 2, GainDb = 3, Solo = true }).Process(low);
        Assert.IsTrue(ChannelDb(low, 0) < -30);
    }

    [TestMethod]
    public void OutputGainAndLayout()
    {
        var x = Tone(1000, 0.25, 0.25);
        var eq = new Equalizer();
        eq.Update(new EqConfig { Expert = true, OutputDb = 6, Bands = [] });
        eq.Process(x);
        Assert.AreEqual(Db.FromGain(0.25) + 6, ChannelDb(x, 0), 0.1);

        Equalizer.Layout(EqBandTypes.LowPass, 18, 0.707, out var types, out _);
        CollectionAssert.AreEqual(new[] { Biquad.LowPass1, EqBandTypes.LowPass }, types);
        Equalizer.Layout(EqBandTypes.HighPass, 48, 0.707, out types, out _);
        Assert.AreEqual(4, types.Length);
    }

    [TestMethod]
    public void SoftKneeIsSmooth()
    {
        // Hard knee: nothing below the threshold. Soft knee: starts gently before it, same far above.
        Assert.AreEqual(0, Compressor.GainReduction(-21, -20, 4, 0), 1e-9);
        Assert.IsTrue(Compressor.GainReduction(-21, -20, 4, 6) > 0);
        Assert.AreEqual(Compressor.GainReduction(0, -20, 4, 0), Compressor.GainReduction(0, -20, 4, 6), 1e-9);
        double a = Compressor.GainReduction(-23, -20, 4, 6), b = Compressor.GainReduction(-23.001, -20, 4, 6);
        Assert.AreEqual(a, b, 0.01); // continuous at the knee edge
    }

    [TestMethod]
    public void ParallelMixKeepsSomeOfTheOriginal()
    {
        var c = new Compressor();
        c.Update(new CompressorConfig { Expert = true, ThresholdDb = -40, Ratio = 20, AttackMs = 1, ReleaseMs = 50, Mix = 0.5 });
        var x = Enumerable.Repeat(1f, 48000).ToArray();
        c.Process(x);
        Assert.IsTrue(x[^1] > 0.5f && x[^1] < 0.55f, $"got {x[^1]}"); // half dry (0.5) + a little compressed
    }

    [TestMethod]
    public void LookaheadDelaysTheSound()
    {
        var g = new NoiseGate();
        g.Update(new GateConfig { Expert = true, ThresholdDb = -60, RangeDb = 0, AttackMs = 0.1, LookaheadMs = 5 }); // range 0 dB: never closes
        var x = new float[1000];
        x[0] = 1; x[1] = 1; // a click at the start
        g.Process(x);
        int delay = (int)(0.005 * 48000);
        Assert.AreEqual(0, x[0], 1e-6);
        Assert.AreEqual(1, x[delay * 2], 0.01);
    }

    [TestMethod]
    public void GateCanIgnoreRumble()
    {
        var g = new NoiseGate();
        g.Update(new GateConfig { Expert = true, ThresholdDb = -30, AttackMs = 1, HoldMs = 0, ReleaseMs = 5, SidechainLowCutHz = 400 });
        var rumble = Tone(40, 0.3, 0.3); // loud, but only bass
        g.Process(rumble);
        Assert.IsTrue(ChannelDb(rumble, 0) < -40, "the gate shouldn't open for rumble");
    }

    [TestMethod]
    public void ExpertSettingsAreKeptInRange()
    {
        var s = new AppSettings();
        var n = new NodeConfig { Id = "e", Type = NodeTypes.Eq };
        n.Fx.Eq.Bands = Enumerable.Range(0, 40).Select(_ => new EqBand { Slope = 7, Channel = "nope", Type = "weird", Q = 99 }).ToList();
        n.Fx.Compressor.Detection = "x";
        n.Fx.Compressor.Mix = 3;
        s.Graph.Nodes.Add(n);
        SettingsStore.Normalize(s);
        var eq = s.Graph.Nodes.First(x => x.Id == "e").Fx;
        Assert.AreEqual(EqConfig.MaxBands, eq.Eq.Bands.Count);
        Assert.AreEqual(12, eq.Eq.Bands[0].Slope);
        Assert.AreEqual(EqChannels.Stereo, eq.Eq.Bands[0].Channel);
        Assert.AreEqual(EqBandTypes.Peak, eq.Eq.Bands[0].Type);
        Assert.AreEqual(30, eq.Eq.Bands[0].Q);
        Assert.AreEqual(CompressorDetection.Peak, eq.Compressor.Detection);
        Assert.AreEqual(1, eq.Compressor.Mix);
    }
}

[TestClass]
public class BugScrubTests
{
    private static (SoundSocket.Api.AppState State, string Path) NewState()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-scrub-{Guid.NewGuid():n}.json");
        var store = new SettingsStore(path);
        var s = SettingsStore.Normalize(new AppSettings());
        s.Graph.Links.Add(new LinkConfig { Id = "w1", From = "mic", To = "speakers" });
        s = SettingsStore.Normalize(s);
        return (new SoundSocket.Api.AppState(store, s, new SoundSocket.Audio.NullBackend()), path);
    }

    [TestMethod]
    public void MuteMonitorAndWireHotkeysWork()
    {
        var (st, path) = NewState();
        try
        {
            StringAssert.Contains(st.RunAction(HotkeyActions.ToggleMute, "mic"), "muted");
            Assert.IsTrue(st.Settings.Graph.Nodes.First(n => n.Id == "mic").Muted);
            StringAssert.Contains(st.RunAction(HotkeyActions.ToggleMonitor, "mic"), "monitor on");
            Assert.IsTrue(st.Settings.Graph.Nodes.First(n => n.Id == "mic").Monitor);
            StringAssert.Contains(st.RunAction(HotkeyActions.ToggleLink, "w1"), "Wire muted");
            Assert.IsTrue(st.Settings.Graph.Links.First(l => l.Id == "w1").Muted);
        }
        finally { st.Dispose(); File.Delete(path); }
    }

    [TestMethod]
    public void WindowSaveDoesNotUndoAHotkey()
    {
        var (st, path) = NewState();
        try
        {
            int seen = st.Revision;
            var windowCopy = st.Settings;                       // the window's copy
            st.RunAction(HotkeyActions.ToggleMute, "mic");      // a hotkey meanwhile
            windowCopy.Graph.Nodes.First(n => n.Id == "speakers").GainDb = -6; // the user moves a knob
            bool rebased = st.UpdateFromWindow(windowCopy, seen);
            var now = st.Settings;
            Assert.IsTrue(rebased);
            Assert.IsTrue(now.Graph.Nodes.First(n => n.Id == "mic").Muted, "the hotkey's mute must survive");
            Assert.AreEqual(-6, now.Graph.Nodes.First(n => n.Id == "speakers").GainDb, "and so must the knob");

            // A window that has seen everything just saves normally.
            var fresh = st.Settings;
            fresh.Graph.Nodes.First(n => n.Id == "mic").Muted = false;
            Assert.IsFalse(st.UpdateFromWindow(fresh, st.Revision));
            Assert.IsFalse(st.Settings.Graph.Nodes.First(n => n.Id == "mic").Muted);
        }
        finally { st.Dispose(); File.Delete(path); }
    }

    [TestMethod]
    public void RecordingIsPlayableBeforeItsClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-rec-{Guid.NewGuid():n}.wav");
        var w = new WavWriter(path, 48000, 2);
        try
        {
            var second = new float[48000 * 2];
            for (int i = 0; i < 3; i++) w.Write(second);
            // Read the header while it's still recording (as if the PC had crashed now).
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var head = new byte[44];
            fs.ReadExactly(head);
            int dataSize = BitConverter.ToInt32(head, 40);
            Assert.IsTrue(dataSize >= 2 * 48000 * 4, $"header says {dataSize} bytes");
        }
        finally { w.Dispose(); File.Delete(path); }
    }

    [TestMethod]
    public void MoreKeysCanBeHotkeys()
    {
        Assert.AreEqual(0x14u, KeyCombo.Parse("CapsLock")!.Value.VirtualKey);
        Assert.AreEqual(0x09u, KeyCombo.Parse("Tab")!.Value.VirtualKey);
        Assert.AreEqual(0x6Bu, KeyCombo.Parse("NumAdd")!.Value.VirtualKey);
        Assert.AreEqual(0x61u, KeyCombo.Parse("Num1")!.Value.VirtualKey);
        Assert.IsNull(KeyCombo.Parse("Num12"));
    }

    [TestMethod]
    public void BrokenIdsInSharedSetupsAreFixed()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "", Type = NodeTypes.Gain });
        s.Graph.Links.Add(new LinkConfig { Id = "same", From = "mic", To = "speakers" });
        s.Graph.Nodes.Add(new NodeConfig { Id = "out2", Type = NodeTypes.Output });
        s.Graph.Links.Add(new LinkConfig { Id = "same", From = "mic", To = "out2" });
        s.Scenes.Add(new SceneConfig { Id = "x" });
        s.Scenes.Add(new SceneConfig { Id = "x" });
        SettingsStore.Normalize(s);
        Assert.IsTrue(s.Graph.Nodes.All(n => !string.IsNullOrEmpty(n.Id)));
        Assert.AreEqual(s.Graph.Links.Count, s.Graph.Links.Select(l => l.Id).Distinct().Count());
        Assert.AreEqual(2, s.Scenes.Select(x => x.Id).Distinct().Count());
        _ = SceneConfig.Capture("ok", s.Graph); // used to crash on duplicate wire ids
    }

    [TestMethod]
    public void PedalSettingsApplyOnTheAudioThread()
    {
        var p = new PedalProcessor(NodeTypes.Gain);
        p.Update(new FxConfig { Gain = new GainConfig { GainDb = -6 } });
        var x = new float[] { 1, 1 };
        p.Process(x); // picked up at the start of the block
        Assert.AreEqual(Db.ToGain(-6), x[0], 1e-4);
    }
}

[TestClass]
public class FlipFlopTests
{
    [TestMethod]
    public void SecondOutputOnlyOnFlipFlopSwitches()
    {
        var s = new AppSettings();
        var sw = new NodeConfig { Id = "ff", Type = NodeTypes.Switch };
        sw.Fx.Switch.Mode = SwitchModes.FlipFlop;
        var plain = new NodeConfig { Id = "sw", Type = NodeTypes.Switch };
        s.Graph.Nodes.AddRange([sw, plain, new NodeConfig { Id = "spk2", Type = NodeTypes.Output }]);
        s.Graph.Links.Add(new LinkConfig { Id = "a", From = "mic", To = "ff" });
        s.Graph.Links.Add(new LinkConfig { Id = "b", From = "ff", To = "speakers" });
        s.Graph.Links.Add(new LinkConfig { Id = "c", From = "ff", To = "spk2", FromPort = Ports.Out2 });
        s.Graph.Links.Add(new LinkConfig { Id = "d", From = "ff", To = "speakers", FromPort = Ports.Out2 }); // both outputs to one place is allowed
        s.Graph.Links.Add(new LinkConfig { Id = "e", From = "sw", To = "spk2", FromPort = Ports.Out2 });  // not flip/flop: back to the normal output
        SettingsStore.Normalize(s);
        Assert.AreEqual(Ports.Out2, s.Graph.Links.First(l => l.Id == "c").FromPort);
        Assert.IsNotNull(s.Graph.Links.FirstOrDefault(l => l.Id == "d"));
        Assert.IsNull(s.Graph.Links.First(l => l.Id == "e").FromPort);
    }

    [TestMethod]
    public void FlipFlopPedalAlwaysPassesSound()
    {
        // The wires do the switching; the pedal itself stays open on both settings.
        var g = new SmoothGain();
        g.UpdateSwitch(new SwitchConfig { On = false, Mode = SwitchModes.FlipFlop, FadeMs = 1 });
        var x = Enumerable.Repeat(1f, 4800).ToArray();
        g.Process(x);
        Assert.AreEqual(1f, x[^1], 1e-3);
    }

    [TestMethod]
    public void HotkeySaysWhichOutput()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-ff-{Guid.NewGuid():n}.json");
        var s = new AppSettings();
        var sw = new NodeConfig { Id = "ff", Type = NodeTypes.Switch };
        sw.Fx.Switch.Mode = SwitchModes.FlipFlop;
        s.Graph.Nodes.Add(sw);
        var st = new SoundSocket.Api.AppState(new SettingsStore(path), SettingsStore.Normalize(s), new SoundSocket.Audio.NullBackend());
        try
        {
            StringAssert.Contains(st.RunAction(HotkeyActions.ToggleSwitch, "ff"), "Out 2");
            StringAssert.Contains(st.RunAction(HotkeyActions.ToggleSwitch, "ff"), "Out 1");
        }
        finally { st.Dispose(); File.Delete(path); }
    }
}

[TestClass]
public class ReplayAndMidiTests
{
    [TestMethod]
    public void ReplayKeepsOnlyTheNewestAudio()
    {
        var r = new ReplayBuffer(1); // 1 second
        var x = new float[48000 * 2];
        for (int i = 0; i < x.Length; i++) x[i] = 0.25f;
        r.Write(x);
        for (int i = 0; i < x.Length / 2; i++) x[i] = 0.5f; // the last half second is louder
        r.Write(x.AsSpan(0, x.Length / 2));
        Assert.AreEqual(1.0, r.Available, 0.001);

        var path = Path.Combine(Path.GetTempPath(), $"ss-replay-{Guid.NewGuid():n}.wav");
        try
        {
            Assert.AreEqual(1.0, r.Save(path), 0.001);
            var bytes = File.ReadAllBytes(path);
            Assert.AreEqual(44 + 48000 * 2 * 2, bytes.Length);
            short first = BitConverter.ToInt16(bytes, 44), last = BitConverter.ToInt16(bytes, bytes.Length - 2);
            Assert.AreEqual(0.25, first / 32768.0, 0.01); // oldest kept audio
            Assert.AreEqual(0.5, last / 32768.0, 0.01);   // newest
        }
        finally { File.Delete(path); }

        r.Resize(2);
        Assert.AreEqual(2, r.Seconds);
        Assert.AreEqual(1.0, r.Available, 0.001); // keeps what it had
        Assert.AreEqual(0, new ReplayBuffer(5).Save(Path.Combine(Path.GetTempPath(), "never.wav"))); // empty: nothing saved
    }

    [TestMethod]
    public void MidiBytesBecomeMessages()
    {
        var got = new List<(int, int, int)>();
        var p = new SoundSocket.Platform.MidiParser((s, a, b) => got.Add((s, a, b)));
        // CC 7 = 100, then running status (no status byte) CC 7 = 50 with a clock byte in between,
        // then SysEx (ignored), then note on 36.
        p.Feed([0xB0, 7, 100, 7, 0xF8, 50, 0xF0, 1, 2, 3, 0xF7, 0x99, 36, 127]);
        CollectionAssert.AreEqual(new[] { (0xB0, 7, 100), (0xB0, 7, 50), (0x99, 36, 127) }, got);
    }

    [TestMethod]
    public void KnobsFeelLikeFaders()
    {
        Assert.AreEqual(0, SoundSocket.Api.MidiControl.KnobToDb(127), 1e-9);
        Assert.AreEqual(-60, SoundSocket.Api.MidiControl.KnobToDb(0), 1e-9);
        Assert.AreEqual(-12, SoundSocket.Api.MidiControl.KnobToDb(64), 0.2); // halfway ≈ -12 dB
    }

    [TestMethod]
    public void KnobsSetVolumes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-midi-{Guid.NewGuid():n}.json");
        var s = new AppSettings();
        var fader = new NodeConfig { Id = "f", Type = NodeTypes.Fader };
        s.Graph.Nodes.Add(fader);
        s.Graph.Links.Add(new LinkConfig { Id = "w", From = "mic", To = "speakers" });
        var st = new SoundSocket.Api.AppState(new SettingsStore(path), SettingsStore.Normalize(s), new SoundSocket.Audio.NullBackend());
        try
        {
            st.ApplyKnobs([(MidiActions.NodeVolume, "mic", 64), (MidiActions.LinkVolume, "w", 0), (MidiActions.FaderLevel, "f", 127)]);
            var now = st.Settings;
            Assert.AreEqual(-12, now.Graph.Nodes.First(n => n.Id == "mic").GainDb, 0.2);
            Assert.AreEqual(-60, now.Graph.Links.First(l => l.Id == "w").GainDb, 0.01);
            Assert.AreEqual(1, now.Graph.Nodes.First(n => n.Id == "f").Fx.Fader.Level, 0.001);
            StringAssert.Contains(st.RunAction(HotkeyActions.SaveReplay, null), "Instant replay");
        }
        finally { st.Dispose(); File.Delete(path); }
    }
}

[TestClass]
public class EchoCancellerTests
{
    private const int Fs = 48000;

    // A room: the speaker sound comes back 60 ms later at 60%, plus a short decaying tail.
    private static float[] Room(float[] spk)
    {
        var rng = new Random(7);
        int d = (int)(0.06 * Fs), tail = (int)(0.04 * Fs);
        var h = new double[d + tail];
        h[d] = 0.6;
        for (int i = 1; i < tail; i++) h[d + i] = (rng.NextDouble() * 2 - 1) * 0.08 * Math.Exp(-i / (0.01 * Fs));
        var y = new float[spk.Length];
        for (int n = 0; n < spk.Length; n++)
        {
            double acc = 0;
            for (int k = d; k < h.Length && k <= n; k++) if (h[k] != 0) acc += h[k] * spk[n - k];
            y[n] = (float)acc;
        }
        return y;
    }

    private static float[] Noise(int n, int seed, double amp)
    {
        var r = new Random(seed);
        var x = new float[n];
        for (int i = 0; i < n; i++) x[i] = (float)((r.NextDouble() * 2 - 1) * amp);
        return x;
    }

    /// <summary>Runs mono mic + speaker signals through the pedal in 10 ms blocks; returns the (mono) output.</summary>
    private static float[] Run(EchoCanceller ec, float[] mic, float[] spk)
    {
        int block = 480;
        var outp = new float[mic.Length];
        var x = new float[block * 2];
        var side = new float[block * 2];
        for (int s = 0; s + block <= mic.Length; s += block)
        {
            for (int i = 0; i < block; i++)
            {
                x[2 * i] = x[2 * i + 1] = mic[s + i];
                side[2 * i] = side[2 * i + 1] = spk[s + i];
            }
            ec.SetSidechain(side);
            ec.Process(x);
            for (int i = 0; i < block; i++) outp[s + i] = x[2 * i];
        }
        return outp;
    }

    private static double PowDb(float[] x, double from, double to)
    {
        double s = 0; int a = (int)(from * Fs), b = (int)(to * Fs);
        for (int i = a; i < b; i++) s += x[i] * x[i];
        return 10 * Math.Log10(s / (b - a) + 1e-20);
    }

    /// <summary>Strength of a sine at hz between two times (phase doesn't matter).</summary>
    private static double ToneDb(float[] x, double hz, double from, double to)
    {
        double c = 0, sn = 0; int a = (int)(from * Fs), b = (int)(to * Fs);
        for (int i = a; i < b; i++) { double w = 2 * Math.PI * hz * i / Fs; c += x[i] * Math.Cos(w); sn += x[i] * Math.Sin(w); }
        return 20 * Math.Log10(2 * Math.Sqrt(c * c + sn * sn) / (b - a) + 1e-20);
    }

    [TestMethod]
    public void RemovesTheEcho()
    {
        int n = 6 * Fs;
        var spk = Noise(n, 1, 0.3);
        var mic = Room(spk);
        var outp = Run(new EchoCanceller(), mic, spk);
        double removed = PowDb(mic, 4, 6) - PowDb(outp, 4, 6);
        Assert.IsTrue(removed > 20, $"only removed {removed:F1} dB");
    }

    [TestMethod]
    public void KeepsYourVoiceWhileTheyTalk()
    {
        int n = 7 * Fs;
        var spk = Noise(n, 2, 0.3);
        var mic = Room(spk);
        for (int i = 4 * Fs; i < 6 * Fs; i++) mic[i] += (float)(0.15 * Math.Sin(2 * Math.PI * 300 * i / Fs)); // you talk over them
        var outp = Run(new EchoCanceller(), mic, spk);
        double voiceIn = 20 * Math.Log10(0.15), voiceOut = ToneDb(outp, 300, 4.3, 5.8);
        Assert.IsTrue(voiceOut > voiceIn - 3, $"your voice dropped by {voiceIn - voiceOut:F1} dB");
        // and the echo is still removed after you stop
        Assert.IsTrue(PowDb(mic, 6.2, 7) - PowDb(outp, 6.2, 7) > 15);
    }

    [TestMethod]
    public void PassesTheMicWhenTheSpeakersAreSilent()
    {
        int n = 2 * Fs;
        var mic = new float[n];
        for (int i = 0; i < n; i++) mic[i] = (float)(0.2 * Math.Sin(2 * Math.PI * 440 * i / Fs));
        var outp = Run(new EchoCanceller(), mic, new float[n]);
        Assert.AreEqual(ToneDb(mic, 440, 0.5, 1.9), ToneDb(outp, 440, 0.5, 1.9), 0.5);
    }

    [TestMethod]
    public void SpeakerSocketIsKept()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "ec", Type = NodeTypes.EchoCancel });
        s.Graph.Links.Add(new LinkConfig { Id = "m", From = "mic", To = "ec" });
        s.Graph.Nodes.Add(new NodeConfig { Id = "spk", Type = NodeTypes.Loopback });
        s.Graph.Links.Add(new LinkConfig { Id = "r", From = "spk", To = "ec", ToPort = Ports.Side });
        SettingsStore.Normalize(s);
        Assert.AreEqual(Ports.Side, s.Graph.Links.First(l => l.Id == "r").ToPort);
    }
}

[TestClass]
public class SwitchBypassTests
{
    [TestMethod]
    public void SwitchesAndSlidersCantBeBypassed()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "sw", Type = NodeTypes.Switch, Bypass = true });
        s.Graph.Nodes.Add(new NodeConfig { Id = "f", Type = NodeTypes.Fader, Bypass = true });
        s.Graph.Nodes.Add(new NodeConfig { Id = "g", Type = NodeTypes.Gain, Bypass = true });
        SettingsStore.Normalize(s);
        Assert.IsFalse(s.Graph.Nodes.First(n => n.Id == "sw").Bypass);
        Assert.IsFalse(s.Graph.Nodes.First(n => n.Id == "f").Bypass);
        Assert.IsTrue(s.Graph.Nodes.First(n => n.Id == "g").Bypass); // other pedals still can

        var path = Path.Combine(Path.GetTempPath(), $"ss-byp-{Guid.NewGuid():n}.json");
        var st = new SoundSocket.Api.AppState(new SettingsStore(path), s, new SoundSocket.Audio.NullBackend());
        try
        {
            StringAssert.Contains(st.RunAction(HotkeyActions.ToggleBypass, "sw"), "can't be bypassed");
            Assert.IsFalse(st.Settings.Graph.Nodes.First(n => n.Id == "sw").Bypass);
        }
        finally { st.Dispose(); File.Delete(path); }
    }
}

[TestClass]
public class BugScrub2Tests
{
    [TestMethod]
    public void SavingAMissingReplayNodeSaysSo()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-rp-{Guid.NewGuid():n}.json");
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "rp", Type = NodeTypes.Replay, Name = "Replay" });
        s.Graph.Links.Add(new LinkConfig { Id = "w", From = "mic", To = "rp" });
        var st = new SoundSocket.Api.AppState(new SettingsStore(path), SettingsStore.Normalize(s), new SoundSocket.Audio.NullBackend());
        try
        {
            StringAssert.Contains(st.RunAction(HotkeyActions.SaveReplay, "gone"), "doesn't exist");
            StringAssert.Contains(st.RunAction(HotkeyActions.SaveReplay, "mic"), "doesn't exist"); // not a replay node
        }
        finally { st.Dispose(); File.Delete(path); }
    }

    [TestMethod]
    public void ShutdownSavesRecentKnobChanges()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-sd-{Guid.NewGuid():n}.json");
        var st = new SoundSocket.Api.AppState(new SettingsStore(path), SettingsStore.Normalize(new AppSettings()), new SoundSocket.Audio.NullBackend());
        try
        {
            st.ApplyKnobs([(MidiActions.NodeVolume, "mic", 0)]); // saved later (debounced)
            st.Dispose();
            var saved = new SettingsStore(path).Load();
            Assert.AreEqual(-60, saved.Graph.Nodes.First(n => n.Id == "mic").GainDb, 0.01);
        }
        finally { File.Delete(path); }
    }
}

[TestClass]
public class ReplayEditTests
{
    private static ReplayTake Take(double seconds, short level = 16384)
    {
        var d = new short[(int)(seconds * 48000) * 2];
        Array.Fill(d, level);
        return new ReplayTake(d);
    }

    [TestMethod]
    public void TrimKeepsOnlyThePickedPart()
    {
        var t = Take(10);
        var r = t.Render(new ReplayEdit { Start = 2, End = 5 });
        Assert.AreEqual(3 * 48000 * 2, r.Length);
        Assert.AreEqual(0.5f, r[1000], 0.001f);
    }

    [TestMethod]
    public void VolumeAndFadesShapeTheClip()
    {
        var t = Take(4);
        var r = t.Render(new ReplayEdit { GainDb = -6.0206, FadeInMs = 500, FadeOutMs = 1000 });
        Assert.AreEqual(0f, r[0], 0.001f);                       // starts silent
        Assert.AreEqual(0.25f, r[2 * 48000 * 2], 0.002f);        // middle: half of 0.5
        Assert.AreEqual(0f, r[^1], 0.002f);                       // ends silent
        Assert.IsTrue(r[(int)(0.25 * 48000) * 2] is > 0.05f and < 0.25f); // halfway through the fade in
    }

    [TestMethod]
    public void SillyEditsAreMadeSafe()
    {
        var e = new ReplayEdit { Start = 50, End = -3, GainDb = 99, FadeInMs = 9e9, FadeOutMs = double.NaN }.Clamped(10);
        Assert.IsTrue(e.Start < e.End && e.End <= 10 && e.End - e.Start >= 0.049);
        Assert.AreEqual(24, e.GainDb);
        Assert.IsTrue(e.FadeInMs + e.FadeOutMs <= (e.End - e.Start) * 1000 + 0.001);
        var loud = Take(1, 30000).Render(new ReplayEdit { GainDb = 24 });
        Assert.IsTrue(loud.All(v => v <= 1f)); // never past the top
    }

    [TestMethod]
    public void WavComesOutReadable()
    {
        var samples = Take(1).Render();
        var back = SoundStore.Decode(ReplayTake.ToWav(samples));
        Assert.AreEqual(samples.Length, back.Length);
        Assert.AreEqual(samples[500], back[500], 0.0001f);
    }

    [TestMethod]
    public void PeaksAndLoudestBit()
    {
        var d = new short[48000 * 2 * 2];
        d[48000 * 2 + 10] = 32767 / 2; // one loud sample in the second second
        var t = new ReplayTake(d);
        Assert.AreEqual(0f, t.PeakBetween(0, 0.9), 0.0001f);
        Assert.AreEqual(0.5f, t.PeakBetween(0.9, 2), 0.001f);
        var p = t.Peaks(100);
        Assert.AreEqual(100, p.Length);
        Assert.AreEqual(0.5f, p.Max(), 0.001f);
    }

    [TestMethod]
    public void ReplayNodeCanBeWiredOutButNotInALoop()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "rp", Type = NodeTypes.Replay });
        s.Graph.Nodes.Add(new NodeConfig { Id = "g", Type = NodeTypes.Gain });
        s.Graph.Links.Add(new LinkConfig { Id = "in", From = "mic", To = "rp" });
        s.Graph.Links.Add(new LinkConfig { Id = "out", From = "rp", To = "speakers" });
        s.Graph.Links.Add(new LinkConfig { Id = "a", From = "rp", To = "g" });
        s.Graph.Links.Add(new LinkConfig { Id = "loop", From = "g", To = "rp" });
        var n = SettingsStore.Normalize(s);
        var ids = n.Graph.Links.Select(l => l.Id).ToList();
        CollectionAssert.Contains(ids, "in");
        CollectionAssert.Contains(ids, "out");
        CollectionAssert.Contains(ids, "a");
        CollectionAssert.DoesNotContain(ids, "loop");
    }

    [TestMethod]
    public void PlayingAReplayWithNothingInIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ss-rpe-{Guid.NewGuid():n}.json");
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "rp", Type = NodeTypes.Replay, Name = "Replay" });
        s.Graph.Links.Add(new LinkConfig { Id = "w", From = "mic", To = "rp" });
        var st = new SoundSocket.Api.AppState(new SettingsStore(path), SettingsStore.Normalize(s), new SoundSocket.Audio.NullBackend());
        try
        {
            StringAssert.Contains(st.RunAction(HotkeyActions.PlayReplay, "nope"), "Pick an Instant replay");
            var msg = st.RunAction(HotkeyActions.PlayReplay, "rp");
            Assert.IsTrue(msg.Contains("empty") || msg.Contains("isn't running"), msg);
            StringAssert.Contains(st.RunAction(HotkeyActions.StopReplay, "rp"), "stopped");
            Assert.IsNull(st.Engine.ReplayPosition("rp"));
        }
        finally { st.Dispose(); File.Delete(path); }
    }
}

[TestClass]
public class LeftoverHotkeyTests
{
    [TestMethod]
    public void HotkeysForDeletedThingsAreDropped()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "sb", Type = NodeTypes.Soundboard, Clips = [new ClipConfig { Id = "c1" }] });
        s.Graph.Links.Add(new LinkConfig { Id = "w1", From = "mic", To = "speakers" });
        s.Scenes.Add(new SceneConfig { Id = "sc1", Name = "A" });
        s.Hotkeys =
        [
            new() { Keys = "F1", Action = HotkeyActions.ToggleMute, Target = "mic" },        // keep
            new() { Keys = "F2", Action = HotkeyActions.ToggleMute, Target = "deleted" },    // drop
            new() { Keys = "F3", Action = HotkeyActions.ToggleLink, Target = "w1" },         // keep
            new() { Keys = "F4", Action = HotkeyActions.ToggleLink, Target = "gone" },       // drop
            new() { Keys = "F5", Action = HotkeyActions.Clip, Target = "sb/c1" },            // keep
            new() { Keys = "F6", Action = HotkeyActions.Clip, Target = "sb/nope" },          // drop
            new() { Keys = "F7", Action = HotkeyActions.Scene, Target = "sc-gone" },         // drop
            new() { Keys = "F8", Action = HotkeyActions.Record, Target = null },             // keep (needs none)
            new() { Keys = "F9", Action = HotkeyActions.ToggleBypass, Target = null },       // keep (not picked yet)
            new() { Keys = "F10", Action = HotkeyActions.PushToTalk, Target = "gone-switch" }, // drop
        ];
        var keys = SettingsStore.Normalize(s).Hotkeys.Select(h => h.Keys).ToList();
        CollectionAssert.AreEqual(new[] { "F1", "F3", "F5", "F8", "F9" }, keys);
    }
}

[TestClass]
public class AiNoiseTests
{
    private static MaskNet Model() => MaskNet.Load(AiModels.ModelPath(AiModels.Nsnet2File));

    [TestMethod]
    public void Nsnet2LoadsWithTheRightShape()
    {
        var net = Model();
        Assert.AreEqual(513, net.InputSize);
        Assert.AreEqual(513, net.OutputSize);
        Assert.IsTrue(net.Parameters is > 6_000_000 and < 6_500_000, $"{net.Parameters}");
    }

    [TestMethod]
    public void OurPlayerMatchesMicrosoftsEngine()
    {
        // Reference numbers made by running the same input through Microsoft's ONNX Runtime.
        var expected = new Dictionary<int, float[]>
        {
            [0] = [0.2970843f, 0.3092612f, 0.3363143f, 0.3160153f, 0.4956467f, 0.8847811f, 0.9935020f, 0.9934369f],
            [5] = [0.3001652f, 0.4697948f, 0.2392178f, 0.1158579f, 0.1870312f, 0.2231923f, 0.2179208f, 0.1965582f],
        };
        int[] bins = [0, 1, 50, 100, 256, 400, 511, 512];
        var net = Model();
        var st = net.CreateState();
        var feat = new float[513]; var gain = new float[513];
        for (int t = 0; t < 6; t++)
        {
            for (int k = 0; k < 513; k++) feat[k] = (float)(-4 + 2 * Math.Sin(0.37 * k + 1.3 * t) + 0.5 * Math.Cos((0.051 * k * k) % 7));
            net.Run(st, feat, gain);
            if (expected.TryGetValue(t, out var want))
                for (int i = 0; i < bins.Length; i++) Assert.AreEqual(want[i], gain[bins[i]], 2e-4f, $"frame {t} band {bins[i]}");
        }
        Assert.AreEqual(0.193365, gain.Average(), 2e-4);
    }

    [TestMethod]
    public void Ssns1LoadsAndMatchesOnnxRuntime()
    {
        var net = MaskNet.Load(AiModels.ModelPath(AiModels.Ssns1File));
        Assert.AreEqual(513, net.InputSize);
        Assert.AreEqual(513, net.OutputSize);
        Assert.IsTrue(net.Parameters is > 2_000_000 and < 2_600_000, $"{net.Parameters}");
        // Reference numbers made by running the same input through Microsoft's ONNX Runtime.
        var expected = new Dictionary<int, float[]>
        {
            [0] = [0.0134233f, 0.0214942f, 0.0170176f, 0.0084026f, 0.0060466f, 0.0061547f, 0.0009302f, 0.0009877f],
            [5] = [0.0005903f, 0.0010338f, 0.0005080f, 0.0002972f, 0.0000420f, 0.0000224f, 0.0000014f, 0.0000016f],
        };
        int[] bins = [0, 1, 50, 100, 256, 400, 511, 512];
        var st = net.CreateState();
        var feat = new float[513]; var gain = new float[513];
        for (int t = 0; t < 6; t++)
        {
            for (int k = 0; k < 513; k++) feat[k] = (float)(-4 + 2 * Math.Sin(0.37 * k + 1.3 * t) + 0.5 * Math.Cos((0.051 * k * k) % 7));
            net.Run(st, feat, gain);
            if (expected.TryGetValue(t, out var want))
                for (int i = 0; i < bins.Length; i++) Assert.AreEqual(want[i], gain[bins[i]], 1e-5f, $"frame {t} band {bins[i]}");
        }
    }

    [TestMethod]
    public void MovedDeviceIsFoundByName()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Clear();
        s.Graph.Nodes.Add(new NodeConfig { Id = "mic", Type = NodeTypes.Input, DeviceId = "{old-usb-port}", DeviceName = "Blue Yeti" });
        s.Graph.Nodes.Add(new NodeConfig { Id = "ph", Type = NodeTypes.Output, DeviceId = "{phones}" });            // no name yet
        s.Graph.Nodes.Add(new NodeConfig { Id = "gone", Type = NodeTypes.Input, DeviceId = "{x}", DeviceName = "Unplugged mic" });
        var inputs = new List<SoundSocket.Audio.DeviceInfo> { new("{new-usb-port}", "Blue Yeti", false) };
        var outputs = new List<SoundSocket.Audio.DeviceInfo> { new("{phones}", "Headphones", true) };
        Assert.IsTrue(SoundSocket.Api.AppState.RelinkByName(s, inputs, outputs, []));
        Assert.AreEqual("{new-usb-port}", s.Graph.Nodes.Single(n => n.Id == "mic").DeviceId);   // followed by name
        Assert.AreEqual("Headphones", s.Graph.Nodes.Single(n => n.Id == "ph").DeviceName);      // name noted for next time
        Assert.AreEqual("{x}", s.Graph.Nodes.Single(n => n.Id == "gone").DeviceId);             // not here: left alone
        Assert.IsFalse(SoundSocket.Api.AppState.RelinkByName(s, inputs, outputs, []));                          // nothing more to do
    }

    [TestMethod]
    public void KeybindPopUpSettingIsOffByDefaultAndSaved()
    {
        var s = new AppSettings();
        Assert.IsFalse(s.KeybindNotifications);
        s.KeybindNotifications = true;
        var copy = SettingsStore.Clone(s);
        Assert.IsTrue(copy.KeybindNotifications);
        using var n = KeyNotifierFactory.Create();
        n.Show(""); // nothing to show: no window, no error
    }

    [TestMethod]
    public void Ssns2LoadsAndMatchesOnnxRuntime()
    {
        var net = MaskNet.Load(AiModels.ModelPath(AiModels.Ssns2File));
        Assert.AreEqual(513, net.InputSize);
        Assert.AreEqual(513, net.OutputSize);
        // Reference numbers made by running the same input through Microsoft's ONNX Runtime.
        var expected = new Dictionary<int, float[]>
        {
            [0] = [0.3174896f, 0.3122337f, 0.0817232f, 0.0944354f, 0.0898643f, 0.1697741f, 0.1483274f, 0.1614161f],
            [5] = [0.9451198f, 0.9028752f, 0.4235045f, 0.4400282f, 0.4456461f, 0.8303858f, 0.9375858f, 0.9397155f],
        };
        int[] bins = [0, 1, 50, 100, 256, 400, 511, 512];
        var st = net.CreateState();
        var feat = new float[513]; var gain = new float[513];
        for (int t = 0; t < 6; t++)
        {
            for (int k = 0; k < 513; k++) feat[k] = (float)(-4 + 2 * Math.Sin(0.37 * k + 1.3 * t) + 0.5 * Math.Cos((0.051 * k * k) % 7));
            net.Run(st, feat, gain);
            if (expected.TryGetValue(t, out var want))
                for (int i = 0; i < bins.Length; i++) Assert.AreEqual(want[i], gain[bins[i]], 3e-5f, $"frame {t} band {bins[i]}");
        }
        Assert.AreEqual(AiModels.Ssns2File, AiModels.FileFor(NoiseEngines.Ssns2));
        Assert.IsTrue(NoiseEngines.IsAi(NoiseEngines.Ssns2));
    }

    [TestMethod]
    public void OldSocketAiSettingBecomesSsns1()
    {
        var s = new AppSettings();
        var n = new NodeConfig { Id = "d", Type = NodeTypes.Denoise };
        n.Fx.Denoise.Engine = NoiseEngines.SocketAi;
        s.Graph.Nodes.Add(n);
        SettingsStore.Normalize(s);
        Assert.AreEqual(NoiseEngines.Ssns1, s.Graph.Nodes.Single(x => x.Id == "d").Fx.Denoise.Engine);
        Assert.AreEqual(AiModels.Ssns1File, AiModels.FileFor(NoiseEngines.Ssns1));
        Assert.AreEqual(AiModels.Nsnet2File, AiModels.FileFor(NoiseEngines.Nsnet2));
    }

    private static float[] Stereo(Func<int, double> f, double seconds)
    {
        int n = (int)(seconds * 48000); var x = new float[n * 2];
        for (int i = 0; i < n; i++) { float v = (float)f(i); x[2 * i] = v; x[2 * i + 1] = v; }
        return x;
    }
    private static double Db(ReadOnlySpan<float> x) { double s = 0; foreach (var v in x) s += v * v; return 10 * Math.Log10(s / Math.Max(1, x.Length) + 1e-20); }

    [TestMethod]
    public void RemovesHissAndKeepsStereoTogether()
    {
        var rng = new Random(5);
        var x = Stereo(_ => (rng.NextDouble() * 2 - 1) * 0.08, 3);
        double before = Db(x.AsSpan(48000 * 2));
        var d = new AiDenoiser(Model());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < x.Length; i += 960) d.Process(x.AsSpan(i, Math.Min(960, x.Length - i)));
        double msPerSecond = sw.Elapsed.TotalMilliseconds / 3;
        Console.WriteLine($"NSNet2: {msPerSecond:0} ms of work per second of audio");
        double after = Db(x.AsSpan(48000 * 2));
        Assert.IsTrue(before - after > 20, $"only {before - after:0.0} dB removed");
        Assert.IsTrue(x.All(float.IsFinite));
        for (int i = 0; i < x.Length; i += 2) Assert.AreEqual(x[i], x[i + 1], 1e-5f); // same in both ears
    }

    [TestMethod]
    public void SilenceStaysSilentAndMaxCutLimitsIt()
    {
        var d = new AiDenoiser(Model());
        var z = new float[48000];
        d.Process(z);
        Assert.IsTrue(z.All(v => v == 0));

        var rng = new Random(9);
        var x = Stereo(_ => (rng.NextDouble() * 2 - 1) * 0.08, 2);
        double before = Db(x.AsSpan(48000));
        var gentle = new AiDenoiser(Model());
        gentle.SetMaxReduction(-6);
        for (int i = 0; i < x.Length; i += 960) gentle.Process(x.AsSpan(i, 960));
        double cut = before - Db(x.AsSpan(48000));
        Assert.IsTrue(cut is > 3 and < 7.5, $"cut {cut:0.0} dB with Max cut -6");
    }

    [TestMethod]
    public void EngineSettingIsCleanedUp()
    {
        var s = new AppSettings();
        s.Graph.Nodes.Add(new NodeConfig { Id = "d", Type = NodeTypes.Denoise, Fx = new FxConfig { Denoise = new DenoiseConfig { Engine = "magic", AiReductionDb = -500 } } });
        var d = SettingsStore.Normalize(s).Graph.Nodes.First(n => n.Id == "d").Fx.Denoise;
        Assert.AreEqual(NoiseEngines.Basic, d.Engine);
        Assert.AreEqual(-80, d.AiReductionDb);
    }

    [TestMethod]
    public void PedalFallsBackToBasicUntilTheModelIsReady()
    {
        var p = new PedalProcessor(NodeTypes.Denoise);
        p.Update(new FxConfig { Denoise = new DenoiseConfig { Engine = NoiseEngines.Nsnet2 } });
        var x = new float[960];
        p.Process(x); // settings are picked up at the start of a block
        StringAssert.Contains(p.ReadMeter()!.ToString(), "running = basic"); // Basic while the model loads
        for (int i = 0; i < 1500 && p.ReadMeter()?.ToString()?.Contains("loading = True") == true; i++) { p.Process(x); Thread.Sleep(10); }
        p.Process(x);
        StringAssert.Contains(p.ReadMeter()!.ToString(), "running = nsnet2");
    }
}

[TestClass]
public class Scrub3Tests
{
    [TestMethod]
    public void RecordingCarriesOnWhenWiresChange()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ss-rec-{Guid.NewGuid():n}");
        var s = new AppSettings { RecordingsFolder = dir };
        s.Graph.Nodes.Clear(); s.Graph.Links.Clear();
        s.Graph.Nodes.Add(new NodeConfig { Id = "sb", Type = NodeTypes.Soundboard, Name = "Board" });
        s.Graph.Nodes.Add(new NodeConfig { Id = "rec", Type = NodeTypes.Recorder, Name = "Take" });
        s.Graph.Links.Add(new LinkConfig { Id = "w1", From = "sb", To = "rec" });
        s = SettingsStore.Normalize(s);
        using var engine = new AudioEngine(new SoundSocket.Audio.NullBackend());
        try
        {
            engine.Start(s);
            engine.SetRecording(true);
            Thread.Sleep(300);
            // Change the wiring: a new gain pedal in between (the engine rebuilds).
            var s2 = SettingsStore.Clone(s);
            s2.Graph.Nodes.Add(new NodeConfig { Id = "g", Type = NodeTypes.Gain });
            s2.Graph.Links.Clear();
            s2.Graph.Links.Add(new LinkConfig { Id = "a", From = "sb", To = "g" });
            s2.Graph.Links.Add(new LinkConfig { Id = "b", From = "g", To = "rec" });
            engine.Apply(SettingsStore.Normalize(s2));
            Thread.Sleep(300);
            engine.SetRecording(false);
            var files = Directory.GetFiles(dir, "*.wav");
            Assert.AreEqual(1, files.Length, string.Join(", ", files.Select(Path.GetFileName)));
            Assert.IsTrue(new FileInfo(files[0]).Length > 44 + 48000 * 4 * 0.4, "the file should hold both halves");
        }
        finally { engine.Stop(); try { Directory.Delete(dir, true); } catch { } }
    }

    [TestMethod]
    public void RecorderDeletedMidRecordingStillFinishesItsFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"ss-rec2-{Guid.NewGuid():n}");
        var s = new AppSettings { RecordingsFolder = dir };
        s.Graph.Nodes.Clear(); s.Graph.Links.Clear();
        s.Graph.Nodes.Add(new NodeConfig { Id = "sb", Type = NodeTypes.Soundboard });
        s.Graph.Nodes.Add(new NodeConfig { Id = "rec", Type = NodeTypes.Recorder, Name = "Gone" });
        s.Graph.Links.Add(new LinkConfig { Id = "w1", From = "sb", To = "rec" });
        s = SettingsStore.Normalize(s);
        using var engine = new AudioEngine(new SoundSocket.Audio.NullBackend());
        try
        {
            engine.Start(s);
            engine.SetRecording(true);
            Thread.Sleep(250);
            var s2 = SettingsStore.Clone(s);
            s2.Graph.Nodes.RemoveAll(n => n.Id == "rec"); s2.Graph.Links.Clear();
            engine.Apply(SettingsStore.Normalize(s2));
            var f = Directory.GetFiles(dir, "*.wav").Single();
            using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.None); // closed, so it can be opened alone
            Assert.IsTrue(fs.Length > 44);
        }
        finally { engine.Stop(); try { Directory.Delete(dir, true); } catch { } }
    }
}
