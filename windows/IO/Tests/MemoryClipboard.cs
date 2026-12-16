using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// Tests drive each interleaving at an API boundary. Some also supply a dedicated clipboard queue.
internal sealed class MemoryClipboard : IClipboardSystem
{
    private readonly Dictionary<string, uint> registered = [];
    internal readonly Dictionary<uint, byte[]?> Data = [];
    internal readonly List<uint> Reads = [];
    internal readonly List<(int Opening, uint Format)> Writes = [];
    internal bool Busy, Excluded, Stopped;
    internal int Empties, FailedPosts;
    internal Func<int, uint, bool>? Fail;
    internal Action? AfterPublish, Closed, QueriedFormats;
    internal uint? LastReader { get; private set; }
    private int opening;
    private bool opened, written;

    public event Action? Changed;
    private volatile IClipboardOwner? owner;
    public IClipboardOwner? Owner { get => owner; set => owner = value; }
    public nint OwnerWindow { get; private set; }
    public bool Owned => OwnerWindow == 1;
    public bool DefinitelyEmpty => Data.Count == 0;

    internal void LoseOwner()
    {
        OwnerWindow = 0;
        Stopped = true;
    }
    internal Action? CheckingOpen, Opening;
    public bool InUse
    {
        get
        {
            CheckingOpen?.Invoke();
            return Busy || opened;
        }
    }
    public uint Sequence { get; private set; } = 1;
    public uint Register(string name)
    {
        if (!registered.ContainsKey(name)) registered.Add(name, (uint)(0xC000 + registered.Count));
        return registered[name];
    }

    internal ClipboardQueue? Queue;
    internal CancellationToken LastToken { get; private set; }
    public Task<T> InvokeAsync<T>(Func<T> body, CancellationToken token)
    {
        LastToken = token;
        if (Queue != null) return Queue.InvokeAsync(body, token);
        if (Stopped) throw new ClipboardStoppedException("pump stopped");
        token.ThrowIfCancellationRequested();
        if (FailedPosts > 0) { FailedPosts--; throw new Win32Exception(1816); }
        var result = body();
        if (Owner is ClipboardHost.Offer && AfterPublish is { } callback)
        {
            AfterPublish = null;
            callback();
        }
        return Task.FromResult(result);
    }

    public bool TryOpen()
    {
        Opening?.Invoke();
        if (Busy || opened) return false;
        opening++;
        return opened = true;
    }

    public bool Close()
    {
        Check(opened, "balanced clipboard opens");
        // Windows advertises conversions at CloseClipboard. Synthetic one-byte
        // text stands in for all three encodings. Listing an alias is not a read.
        if (written && !SkipTextConversions && Data.TryGetValue(ClipboardFormats.Unicode, out var text))
        {
            if (Data.TryAdd(16, BitConverter.GetBytes(0x0409))) Sequence++;
            if (Data.TryAdd(1, text?.ToArray())) Sequence++;
            if (Data.TryAdd(7, text?.ToArray())) Sequence++;
        }
        if (written && (Data.TryGetValue(ClipboardFormats.DibV5, out var bitmap) ||
            Data.TryGetValue(ClipboardFormats.Dib, out bitmap)))
        {
            if (Data.TryAdd(2, null)) Sequence++;
            if (Data.TryAdd(ClipboardFormats.Dib, bitmap?.ToArray())) Sequence++;
            if (Data.TryAdd(ClipboardFormats.DibV5, bitmap?.ToArray())) Sequence++;
        }
        if (written && Data.ContainsKey(ClipboardFormats.EnhancedMetafile) && Data.TryAdd(3, null)) Sequence++;
        written = false;
        opened = false;
        Closed?.Invoke();
        return true;
    }

    public void Empty()
    {
        Check(opened, "writes must hold the clipboard");
        Empties++;
        if (Fail?.Invoke(Empties, 0) == true) throw new Win32Exception(5);
        Data.Clear();
        OwnerWindow = 1;
        written = true;
        Sequence++;
    }

    public void Set(uint format, byte[]? data)
    {
        Check(opened || Data.ContainsKey(format), "only a render can write without opening");
        if (Fail?.Invoke(Empties, format) == true) throw new Win32Exception(5);
        Writes.Add((opening, format));
        Data[format] = data?.ToArray();
        // An ordinary Set, even a delayed advertisement, can advance the
        // counter. The render may or may not do so on different systems.
        if (opened || AdvanceOnRender) Sequence++;
    }

    public uint[] FormatIds()
    {
        var ids = Data.Keys.ToArray();
        QueriedFormats?.Invoke();
        return ids;
    }

    public List<(uint Format, string? Name)> Formats() =>
        Data.Keys.Select(key => (key, (string?)registered.FirstOrDefault(e => e.Value == key).Key)).ToList();

    public FormatRead Read(uint format, long limit)
    {
        Reads.Add(format);
        if (Data[format] is not { } bytes) return new(ReadStatus.Unreadable);
        if (bytes.Length > limit) return new(ReadStatus.TooLarge);
        return bytes.Length == 0 ? new(ReadStatus.Empty) : new(ReadStatus.Data, bytes.ToArray());
    }

    internal void Foreign(byte value)
    {
        Check(!opened, "another app cannot replace an open clipboard");
        OwnerWindow = 2;
        Data.Clear();
        Data[13] = [value];
        Sequence++;
        Changed?.Invoke();
    }

    internal bool AdvanceOnRender, SkipTextConversions;

    internal void Amend(uint format, byte value)
    {
        Check(!opened, "another app cannot amend an open clipboard");
        Data[format] = [value];
        Sequence++;
    }

    internal byte? Request(uint process)
    {
        LastReader = process;
        if (Data.TryGetValue(13, out var value) && value == null) Owner?.Render(13);
        return Text;
    }

    internal byte? Text => Data.GetValueOrDefault(13u)?[0];
    public void Dispose() { }
}
