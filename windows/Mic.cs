// Always-open microphone with a short pre-roll, so the first word of a dictation is never lost to the
// time a microphone takes to start up after it is opened.
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

class Mic
{
    public const int Rate = 16000;
    const int BufBytes = Rate * 2 / 20, BufCount = 8; // 50 ms buffers
    const int WHDR_DONE = 1, WHDR_PREPARED = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }
    [StructLayout(LayoutKind.Sequential)]
    struct WAVEHDR { public IntPtr lpData; public uint dwBufferLength, dwBytesRecorded; public IntPtr dwUser; public uint dwFlags, dwLoops; public IntPtr lpNext, reserved; }

    [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, uint dev, ref WAVEFORMATEX fmt, IntPtr cb, IntPtr inst, uint flags);
    [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, int size);
    [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
    [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
    [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);

    static readonly int HdrSize = Marshal.SizeOf(typeof(WAVEHDR));
    static readonly int FlagsOffset = (int)Marshal.OffsetOf(typeof(WAVEHDR), "dwFlags");
    static readonly int RecordedOffset = (int)Marshal.OffsetOf(typeof(WAVEHDR), "dwBytesRecorded");

    readonly Action<string> log;
    readonly object sync = new object();
    readonly byte[] ring;
    int ringPos, ringFill;
    MemoryStream capture;
    IntPtr wave;
    IntPtr[] hdrs;
    int lastData;

    public Mic(double preRollSeconds, Action<string> log)
    {
        this.log = log;
        ring = new byte[Math.Max(2, (int)(preRollSeconds * Rate) * 2)];
        new Thread(Pump) { IsBackground = true, Name = "mic", Priority = ThreadPriority.AboveNormal }.Start();
    }

    // True while audio is arriving; a press while it is false fails loudly instead of recording silence.
    public bool Live { get { return wave != IntPtr.Zero && Environment.TickCount - lastData < 1000; } }

    public void StartCapture()
    {
        lock (sync)
        {
            capture = new MemoryStream();
            int start = (ringPos - ringFill + ring.Length) % ring.Length;
            for (int i = 0; i < ringFill; i++) capture.WriteByte(ring[(start + i) % ring.Length]);
        }
    }

    public byte[] StopCapture()
    {
        lock (sync)
        {
            var pcm = capture == null ? new byte[0] : capture.ToArray();
            capture = null;
            return pcm;
        }
    }

    public static byte[] Wav(byte[] pcm)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + pcm.Length); w.Write(new[] { 'W', 'A', 'V', 'E' });
        w.Write(new[] { 'f', 'm', 't', ' ' }); w.Write(16); w.Write((short)1); w.Write((short)1);
        w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(pcm.Length); w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }

    void Deliver(IntPtr data, int n)
    {
        var buf = new byte[n];
        Marshal.Copy(data, buf, 0, n);
        lock (sync)
        {
            if (capture != null) capture.Write(buf, 0, n);
            foreach (var b in buf) { ring[ringPos] = b; ringPos = (ringPos + 1) % ring.Length; }
            ringFill = Math.Min(ring.Length, ringFill + n);
        }
    }

    bool Open()
    {
        var fmt = new WAVEFORMATEX { wFormatTag = 1, nChannels = 1, nSamplesPerSec = Rate, nAvgBytesPerSec = Rate * 2, nBlockAlign = 2, wBitsPerSample = 16 };
        IntPtr h;
        int rc = waveInOpen(out h, 0xFFFFFFFF, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
        if (rc != 0) { log("microphone open failed: " + rc); return false; }
        hdrs = new IntPtr[BufCount];
        for (int i = 0; i < BufCount; i++)
        {
            var hdr = new WAVEHDR { lpData = Marshal.AllocHGlobal(BufBytes), dwBufferLength = BufBytes };
            hdrs[i] = Marshal.AllocHGlobal(HdrSize);
            Marshal.StructureToPtr(hdr, hdrs[i], false);
            waveInPrepareHeader(h, hdrs[i], HdrSize);
            waveInAddBuffer(h, hdrs[i], HdrSize);
        }
        waveInStart(h);
        lastData = Environment.TickCount;
        wave = h;
        log("microphone open");
        return true;
    }

    void Close()
    {
        var h = wave;
        wave = IntPtr.Zero;
        waveInReset(h);
        foreach (var p in hdrs)
        {
            waveInUnprepareHeader(h, p, HdrSize);
            Marshal.FreeHGlobal(((WAVEHDR)Marshal.PtrToStructure(p, typeof(WAVEHDR))).lpData);
            Marshal.FreeHGlobal(p);
        }
        waveInClose(h);
    }

    void Pump()
    {
        int next = 0;
        while (true)
        {
            if (wave == IntPtr.Zero)
            {
                if (!Open()) { Thread.Sleep(5000); continue; }
                next = 0;
            }
            var p = hdrs[next];
            if ((Marshal.ReadInt32(p, FlagsOffset) & WHDR_DONE) != 0)
            {
                int n = Marshal.ReadInt32(p, RecordedOffset);
                if (n > 0) { Deliver(Marshal.ReadIntPtr(p), n); lastData = Environment.TickCount; }
                Marshal.WriteInt32(p, FlagsOffset, WHDR_PREPARED);
                Marshal.WriteInt32(p, RecordedOffset, 0);
                waveInAddBuffer(wave, p, HdrSize);
                next = (next + 1) % BufCount;
                continue;
            }
            // A microphone that stops delivering (unplugged, default device changed) is opened again.
            if (Environment.TickCount - lastData > 3000)
            {
                log("microphone stopped delivering audio; reopening");
                Close();
                continue;
            }
            Thread.Sleep(10);
        }
    }
}
