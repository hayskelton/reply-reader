using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("CloudDesktopSwitch")]

internal interface IPlaybackOutput : IDisposable
{
    double Position { get; }
    int PendingBytes { get; }
    void Write(byte[] data, int count);
    void Pause();
    void Resume();
}

// Owns the WinMM buffers until the audio device returns them. Used on the UI thread.
internal sealed class WaveOutput : IPlaybackOutput
{
    private const uint Mapper = uint.MaxValue;
    private const uint Done = 1;
    private const uint TimeMs = 1, TimeSamples = 2, TimeBytes = 4;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(WaveHeader));
    private readonly Queue<IntPtr> buffers = new Queue<IntPtr>();
    private IntPtr device;
    private int queuedBytes;
    private int returnedBytes;

    internal WaveOutput()
    {
        var format = new WaveFormat {
            Tag = 1, Channels = 1, SamplesPerSecond = SpeechAudio.SampleRate,
            BytesPerSecond = SpeechAudio.BytesPerSecond, BlockAlign = 2, BitsPerSample = 16
        };
        Check(waveOutOpen(out device, Mapper, ref format, IntPtr.Zero, IntPtr.Zero, 0));
    }

    public double Position
    {
        get
        {
            var time = new MediaTime { Type = TimeBytes };
            if (waveOutGetPosition(device, ref time, (uint)Marshal.SizeOf(typeof(MediaTime))) == 0)
            {
                double seconds;
                switch (time.Type)
                {
                    case TimeBytes: seconds = time.Value / (double)SpeechAudio.BytesPerSecond; break;
                    case TimeSamples: seconds = time.Value / (double)SpeechAudio.SampleRate; break;
                    case TimeMs: seconds = time.Value / 1000.0; break;
                    default: seconds = 0; break;
                }
                return Math.Min(queuedBytes / (double)SpeechAudio.BytesPerSecond,
                    Math.Max(seconds, returnedBytes / (double)SpeechAudio.BytesPerSecond));
            }
            return returnedBytes / (double)SpeechAudio.BytesPerSecond;
        }
    }

    public int PendingBytes
    {
        get
        {
            while (buffers.Count > 0)
            {
                IntPtr address = buffers.Peek();
                var header = (WaveHeader)Marshal.PtrToStructure(address, typeof(WaveHeader));
                if ((header.Flags & Done) == 0) break;
                Check(waveOutUnprepareHeader(device, address, HeaderSize));
                buffers.Dequeue();
                Marshal.FreeHGlobal(address);
                returnedBytes += (int)header.Length;
            }
            return queuedBytes - returnedBytes;
        }
    }

    public void Pause() { Check(waveOutPause(device)); }

    public void Resume() { Check(waveOutRestart(device)); }

    public void Write(byte[] data, int count)
    {
        IntPtr address = Marshal.AllocHGlobal((int)HeaderSize + count);
        bool prepared = false;
        try
        {
            IntPtr samples = IntPtr.Add(address, (int)HeaderSize);
            Marshal.Copy(data, 0, samples, count);
            Marshal.StructureToPtr(new WaveHeader { Data = samples, Length = (uint)count }, address, false);
            Check(waveOutPrepareHeader(device, address, HeaderSize));
            prepared = true;
            Check(waveOutWrite(device, address, HeaderSize));
            buffers.Enqueue(address);
            queuedBytes += count;
        }
        catch
        {
            if (!prepared || waveOutUnprepareHeader(device, address, HeaderSize) == 0)
                Marshal.FreeHGlobal(address);
            throw;
        }
    }

    public void Dispose()
    {
        if (device == IntPtr.Zero) return;
        waveOutReset(device);
        while (buffers.Count > 0)
        {
            IntPtr address = buffers.Dequeue();
            if (waveOutUnprepareHeader(device, address, HeaderSize) == 0) Marshal.FreeHGlobal(address);
        }
        waveOutClose(device);
        device = IntPtr.Zero;
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new InvalidOperationException("Windows audio output error " + result + ".");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormat
    {
        internal ushort Tag, Channels;
        internal uint SamplesPerSecond, BytesPerSecond;
        internal ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        internal IntPtr Data;
        internal uint Length, Recorded;
        internal IntPtr User;
        internal uint Flags, Loops;
        internal IntPtr Next, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MediaTime
    {
        internal uint Type, Value, Reserved;
    }

    [DllImport("winmm.dll")]
    private static extern uint waveOutOpen(out IntPtr handle, uint id, ref WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")]
    private static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")]
    private static extern uint waveOutGetPosition(IntPtr handle, ref MediaTime time, uint size);
    [DllImport("winmm.dll")]
    private static extern uint waveOutPause(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint waveOutRestart(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")]
    private static extern uint waveOutClose(IntPtr handle);
}
