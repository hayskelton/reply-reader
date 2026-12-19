using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class LocalVoice : IDisposable
{
    private readonly object sync = new object();
    private readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
    private readonly string folder;
    private Process worker;
    private bool disposed, timingFailed, timedWorker;
    private string TimingFolder { get { return Path.Combine(folder, "hazel-timing-v1"); } }
    private string TimedPython { get { return Path.Combine(TimingFolder, @"Scripts\python.exe"); } }

    private bool TimingAvailable()
    {
        if ((Id != "hazel" && model != "libritts_r") || timingFailed || !File.Exists(TimedPython)) return false;
        if (model == "libritts_r" && !File.Exists(Path.Combine(folder,
            "vits-piper-en_US-libritts_r-medium", "en_US-libritts_r-medium.onnx.json"))) return false;
        try { return File.ReadAllText(Path.Combine(TimingFolder, "ready.txt")).Trim() == "1"; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static System.Collections.Generic.IEnumerable<string> Parts(string passage)
    {
        while (!string.IsNullOrWhiteSpace(passage))
        {
            string part = ReadingSections.OpeningForBuffer(passage);
            if (string.IsNullOrEmpty(part) || !passage.StartsWith(part, StringComparison.Ordinal) ||
                !NarrationText.HasWords(passage.Substring(part.Length)))
            {
                yield return passage;
                yield break;
            }
            yield return part;
            passage = passage.Substring(part.Length).TrimStart();
        }
    }

    internal string Id { get; private set; }
    internal void SwitchSpeaker(string id)
    {
        if (model != "libritts_r" || Array.IndexOf(AgentVoices.Speakers, id) < 0)
            throw new ArgumentException("Unknown local speaker");
        if (Id == id) return;
        openingClip = null;
        openingText = null;
        Id = id;
    }
    internal string Label { get { return char.ToUpperInvariant(Id[0]) + Id.Substring(1); } }
    private readonly string model;

    internal LocalVoice(string folder, string id = "piper")
    {
        this.folder = folder;
        // Only these fixed IDs can reach the worker command line.
        switch (id)
        {
            case "hazel": model = "hfc_female"; break;
            case "ivy": model = "amy"; break;
            case "willow": model = "lessac"; break;
            default:
                if (Array.IndexOf(AgentVoices.Speakers, id) >= 0) model = "libritts_r";
                else { id = "piper"; model = "lessac"; }
                break;
        }
        Id = id;
    }

    private string Python { get { return Path.Combine(folder, @"runtime\Scripts\python.exe"); } }
    internal bool Installed
    {
        get
        {
            string stem = "en_US-" + model + "-medium";
            string dir = Path.Combine(folder, "vits-piper-" + stem);
            return File.Exists(Python) && File.Exists(Path.Combine(dir, stem + ".onnx")) &&
                File.Exists(Path.Combine(dir, "tokens.txt")) && Directory.Exists(Path.Combine(dir, "espeak-ng-data"));
        }
    }

    private Task<bool> warmup;
    // A single in-memory opening for this voice. Never publish preview audio
    // until the fresh read independently produces the exact same first part.
    private string openingText;
    private Task<FollowAlong.LocalClip> openingClip;

    internal void PrepareOpening(string part)
    {
        if (string.IsNullOrWhiteSpace(part) || part.Length > 240 || disposed) return;
        if (part == openingText && openingClip != null &&
            (!openingClip.IsCompleted || openingClip.Result != null)) return;
        if (openingClip != null && !openingClip.IsCompleted) return;
        openingText = part;
        openingClip = PreviewAsync(part);
    }

    private async Task<FollowAlong.LocalClip> PreviewAsync(string part)
    {
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            try
            {
                return await GenerateAlignedAsync(part, limit.Token, true).ConfigureAwait(false);
            }
            catch (Exception) { return null; }
        }
    }

    internal Task<FollowAlong.LocalClip> OpeningFor(string part)
    {
        return openingText == part ? openingClip : null;
    }

    // Discard a fixed phrase once per worker. The same gate protects real audio
    // and warmup, so a Read during startup cannot consume the warmup response.
    internal void Warm() { PreloadAsync(); }

    internal Task<bool> PreloadAsync()
    {
        lock (sync)
        {
            if (disposed) return Task.FromResult(false);
            if (warmup != null && !warmup.IsCompleted) return warmup;
            if (worker != null && !worker.HasExited) return Task.FromResult(true);
            warmup = PrimeAsync();
            return warmup;
        }
    }

    private async Task<bool> PrimeAsync()
    {
        using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            try
            {
                await GenerateCoreAsync("Ready.", limit.Token, true).ConfigureAwait(false);
                return true;
            }
            catch (Exception) { return false; } // A real read will retry and report the error.
        }
    }

    private Process GetWorker()
    {
        lock (sync)
        {
            if (disposed) throw new ObjectDisposedException("LocalVoice");
            if (worker != null && !worker.HasExited) return worker;
            if (worker != null) worker.Dispose();
            worker = null;
            if (!Installed) throw new FileNotFoundException("Local voice unavailable");
            string code;
            using (var source = typeof(LocalVoice).Assembly.GetManifestResourceStream("ReplyReader.LocalVoice"))
            using (var bytes = new MemoryStream())
            {
                source.CopyTo(bytes);
                code = Convert.ToBase64String(bytes.ToArray());
            }
            timedWorker = TimingAvailable();
            var start = new ProcessStartInfo(timedWorker ? TimedPython : Python,
                "-I -u -c \"import base64;exec(base64.b64decode('" + code + "'))\" " +
                (timedWorker ? "--timed " : "") + Id) {
                WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            worker = Process.Start(start);
            worker.BeginErrorReadLine();
            return worker;
        }
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    internal async Task<byte[]> GenerateAsync(string text, CancellationToken token)
    {
        return (await GenerateCoreAsync(text, token, false).ConfigureAwait(false)).Pcm;
    }

    internal async Task<FollowAlong.LocalClip> GenerateAlignedAsync(string text, CancellationToken token, bool priming)
    {
        var clip = await GenerateCoreAsync(text, token, priming).ConfigureAwait(false);
        if (clip.ModelTimed) return clip;
        return await FollowAlong.AlignLocalAsync(clip.Pcm, text, token).ConfigureAwait(false);
    }

    internal static void ReadTimings(BinaryReader reader, string text, FollowAlong.LocalClip clip)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > 100) throw new InvalidDataException();
        if (count == 0) return;
        var source = new PageWords(text);
        int next = 0, lastEnd = 0;
        bool valid = true;
        for (int i = 0; i < count; i++)
        {
            int first = reader.ReadInt32(), end = reader.ReadInt32();
            int beginSample = reader.ReadInt32(), endSample = reader.ReadInt32();
            if (first != next || end <= first || end > source.Count || beginSample < lastEnd ||
                endSample <= beginSample || endSample > clip.Pcm.Length / 2)
                valid = false;
            if (valid && end > first + 1)
            {
                var figure = source.FigureAt(first);
                valid = figure != null && source.FigureAt(end - 1) == figure;
            }
            if (valid)
                clip.Marks.Add(new FollowAlong.TimedWord {
                    Text = source.At(first).Value.ToLowerInvariant(), Ordinal = first + 1,
                    Start = beginSample / 24000.0, End = endSample / 24000.0
                });
            lastEnd = endSample;
            next = end;
        }
        if (!valid || next != source.Count) { clip.Marks.Clear(); return; }
        clip.ModelTimed = true;
        clip.TokenCount = source.Count;
    }

    private FollowAlong.LocalClip Exchange(byte[] input, string text, CancellationToken token, bool priming)
    {
        token.ThrowIfCancellationRequested();
        Process process = null;
        try
        {
            process = GetWorker();
            using (token.Register(() => Stop(process)))
            {
                var writer = new BinaryWriter(process.StandardInput.BaseStream);
                var reader = new BinaryReader(process.StandardOutput.BaseStream);
                writer.Write(input.Length);
                writer.Write(input);
                writer.Flush();
                int count = reader.ReadInt32();
                if (count <= 0 || count % 2 != 0 || count > SpeechAudio.BytesPerSecond * 180)
                    throw new InvalidDataException();
                var clip = new FollowAlong.LocalClip { Pcm = reader.ReadBytes(count) };
                if (clip.Pcm.Length != count) throw new EndOfStreamException();
                if (timedWorker) ReadTimings(reader, text, clip);
                token.ThrowIfCancellationRequested();
                return clip;
            }
        }
        catch
        {
            lock (sync)
            {
                if (process != null && worker == process) { Stop(process); worker = null; process.Dispose(); }
            }
            if (!priming && token.IsCancellationRequested) Warm();
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    internal async Task<FollowAlong.LocalClip> GenerateCoreAsync(string text, CancellationToken token, bool priming)
    {
        // Capture the speaker before queueing. The loaded model serves every agent.
        byte[] input = Encoding.UTF8.GetBytes(model == "libritts_r" ? Id + "\n" + text : text);
        if (input.Length == 0 || input.Length > 65536) throw new InvalidDataException();
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => {
                try { return Exchange(input, text, token, priming); }
                catch (Exception error)
                {
                    if (!timedWorker || timingFailed || disposed || token.IsCancellationRequested) throw;
                    timingFailed = true;
                    EventLog.Write(model == "libritts_r" ? "agent_alignment_fallback" : "hazel_alignment_fallback",
                        "error", error.GetType().Name);
                    return Exchange(input, text, token, priming);
                }
            }, token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            if (worker != null) { Stop(worker); worker.Dispose(); worker = null; }
        }
    }
}

internal sealed partial class ReplyReader
{
    private static string VoiceSetting { get { return Path.Combine(SettingsFolder, "voice.txt"); } }
    private static string Models { get { return Path.Combine(SettingsFolder, "voices"); } }
    private LocalVoice local;
    private readonly AgentVoices agents = AgentVoices.Current.Value;
    private LocalVoice cachedSpeaker, readingSpeaker;
    private LocalVoice ActiveVoice { get { return readingSpeaker ?? local; } }
    private LocalVoice SpeakerFor(ReplyLookupResult result)
    {
        if (result.Target == null || result.Target.IsClaudeCode) return null;
        string id = agents.Resolve(result.Page == null ? null : result.Page.CodexThreadId, result.Target.Title);
        if (id == null || id == "default") return null;
        if (cachedSpeaker == null) cachedSpeaker = new LocalVoice(Models, id);
        else cachedSpeaker.SwitchSpeaker(id);
        return cachedSpeaker;
    }
    private string nextVoice;
    private const string ProviderSlot = "marin";
    private string VoiceSlot { get { return local == null ? ProviderSlot : local.Id; } }
    private string VoiceId { get { return local == null ? speech.Voice : local.Id; } }
    internal static string VoiceName(string id) { return char.ToUpperInvariant(id[0]) + id.Substring(1); }
    private string VoiceLabel { get { return VoiceName(VoiceId); } }
    private string DisplayActivity { get { return activity == SpeechAudio.Playing ? "Reading with " + (readingSpeaker == null ? VoiceLabel : readingSpeaker.Label) : activity; } }

    private void BeginVoice()
    {
        if (local == null) speech.BeginConnection();
        else local.Warm();
    }

    private void AddVoiceMenu(ToolStripMenuItem buffer)
    {
        // A missing preference is a first launch. Never send text to the cloud on a settings error.
        try
        {
            string saved = File.ReadAllText(VoiceSetting).Trim();
            if (saved != ProviderSlot) local = new LocalVoice(Models, saved);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { local = new LocalVoice(Models); }
        catch (UnauthorizedAccessException) { local = new LocalVoice(Models); }
        menu.Opening += (s, e) => buffer.Enabled = local == null;
        AttachVoiceMenu(menu, menu.Items.Count);
    }

    private void AttachVoiceMenu(ContextMenuStrip owner, int index)
    {
        AddVoiceChoices(owner, index, () => nextVoice ?? VoiceSlot, () => reading,
            id => new LocalVoice(Models, id).Installed, SelectVoice, speech.Voice, speech.UsesRealtime);
        if (agents.Entries.Length == 0) return;
        var menu = new ToolStripMenuItem("Voice by agent");
        owner.Items.Insert(index + 1, menu);
        foreach (var item in agents.Entries)
        {
            var row = new ToolStripMenuItem(item.Title);
            menu.DropDownItems.Add(row);
            row.DropDownOpening += (s, e) => {
                while (row.DropDownItems.Count > 0) row.DropDownItems[0].Dispose();
                var choices = new System.Collections.Generic.List<string>(AgentVoices.Speakers);
                choices.Insert(0, "default");
                string chosen = agents.Choice(item);
                foreach (string id in choices)
                {
                    var option = new ToolStripMenuItem(id == "default" ? "Use main voice" :
                        char.ToUpperInvariant(id[0]) + id.Substring(1) + " · local");
                    option.Checked = id == chosen;
                    option.Enabled = id == "default" || new LocalVoice(Models, id).Installed;
                    option.Click += (sender, args) => {
                        try { File.WriteAllText(agents.Setting(item), id); }
                        catch (IOException) { Tell("Could not save the agent voice.", true); }
                        catch (UnauthorizedAccessException) { Tell("Could not save the agent voice.", true); }
                    };
                    row.DropDownItems.Add(option);
                }
            };
            row.DropDownItems.Add("Choose voice");
        }
    }

    private static string VoiceCaption(string id, string providerVoice, bool usesRealtime)
    {
        switch (id)
        {
            case ProviderSlot: return VoiceName(providerVoice) + (usesRealtime ? " \u00b7 OpenAI" : " \u00b7 Speech API");
            case "hazel": return "Hazel \u00b7 Warm (local)";
            case "willow": return "Willow \u00b7 Conversational (local)";
            case "ivy": return "Ivy \u00b7 Steady (local)";
            default: return "Piper \u00b7 Lessac (local)";
        }
    }

    internal static void AddVoiceChoices(ContextMenuStrip owner, int index, Func<string> current,
        Func<bool> busy, Func<string, bool> installed, Action<string> select, string providerVoice, bool usesRealtime)
    {
        var voices = new ToolStripMenuItem("Voice");
        owner.Items.Insert(index, voices);
        owner.Opening += (s, e) => {
            string selected = current();
            string voice = selected == ProviderSlot ? providerVoice : selected;
            voices.Text = (busy() ? "Next voice" : "Voice") + " \u00b7 " + VoiceName(voice);
        };
        foreach (string id in new[] { ProviderSlot, "hazel", "willow", "ivy", "piper" })
        {
            var option = new ToolStripMenuItem(VoiceCaption(id, providerVoice, usesRealtime));
            voices.DropDownItems.Add(option);
            owner.Opening += (s, e) => {
                option.Checked = current() == id;
                option.Enabled = id == ProviderSlot || installed(id);
            };
            option.Click += (s, e) => {
                if (current() != id) select(id);
            };
        }
    }

    private void SelectVoice(string id)
    {
        try
        {
            Directory.CreateDirectory(SettingsFolder);
            File.WriteAllText(VoiceSetting, id);
        }
        catch (IOException) { Tell("Could not save the voice.", true); return; }
        catch (UnauthorizedAccessException) { Tell("Could not save the voice.", true); return; }
        nextVoice = id == VoiceSlot ? null : id;
        if (!reading)
        {
            ApplyNextVoice();
            RefreshReadTarget();
        }
    }

    private void ApplyNextVoice()
    {
        if (closing || reading || nextVoice == null) return;
        string id = nextVoice;
        nextVoice = null;
        CancelTargetPreview();
        ClearPreflight();
        openings.Clear();
        if (local != null) local.Dispose();
        local = id == ProviderSlot ? null : new LocalVoice(Models, id);
        if (chromeBridge != null) chromeBridge.Voice = VoiceId;
        if (panel != null) panel.SetVoice(VoiceId, local != null, speech.UsesRealtime);
        if (local != null) local.Warm();
        nextTargetCheck = 0;
    }
}
