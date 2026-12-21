using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Collections.Generic;
using System.Runtime.Versioning;

namespace Natter.GameVoice;

public readonly record struct ProxVector(double X, double Y, double Z);
public sealed record ProxPose(ProxVector Position, ProxVector Forward, ProxVector Up,
    string Team = "", string Radio = "", double Occlusion = 0, double Reverb = 0);
public sealed record ProxPlayer(int Id, ProxPose Pose);
public sealed record ProxFrame(string? MatchId, ProxPose Local,
    IReadOnlyList<ProxPlayer>? Members = null, int Self = 0);
public readonly record struct ProxLinkState(bool Available, bool Approved, uint Capabilities);

// Windows NatterProxLink v1. One instance, used from a single game adapter worker.
// No disk files, network listener, hosted account or room identifiers are needed.
public sealed class NatterProxLink : IDisposable
{
    // Call only from an explicit player-facing button. Never called by Update.
    public static bool OpenNatter()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { using var process = Process.Start(new ProcessStartInfo("natter://proxlink") { UseShellExecute = true }); return true; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
    private const int Bytes = 65536, WriterOffset = 64, WriterBytes = 32704, ControlOffset = 32768;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex IdPattern = new(@"\A[a-z][a-z0-9.-]{2,94}\z");
    private static readonly Regex LabelPattern = new(@"\A[a-zA-Z0-9-]{0,24}\z");
    private readonly byte[] game, title;
    private byte[] instance = RandomNumberGenerator.GetBytes(16), nonce = new byte[16];
    private MemoryMappedFile? mapping;
    private MemoryMappedViewAccessor? view;
    private Mutex? mutex;
    private int slot;
    private uint sequence, offerFlags;
    private ulong tick, heartbeat;
    private long heartbeatChanged, reconnectAt;
    private bool disposed;

    public NatterProxLink(string gameId, string displayName)
    {
        if (gameId is null || !IdPattern.IsMatch(gameId)) throw new ArgumentException("Use a stable lowercase game identifier.", nameof(gameId));
        if (displayName is null || displayName.Length == 0 || displayName != displayName.Trim()
            || Regex.IsMatch(displayName, @"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]")) throw new ArgumentException("Use a plain game title.", nameof(displayName));
        game = Utf8.GetBytes(gameId); title = Utf8.GetBytes(displayName);
        if (title.Length > 72) throw new ArgumentException("Game title must fit in 72 UTF-8 bytes.", nameof(displayName));
    }

    // Call around six times per second. Pass null in menus or outside a match.
    // The host displays its own approval prompt; publishing never approves itself.
    public ProxLinkState Update(ProxFrame? frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!OperatingSystem.IsWindows()) return default;
        byte[]? sample;
        try { sample = frame is null ? null : Encode(frame); }
        catch { Withdraw(); throw; }
        if (view is null)
        {
            if (!Connect()) return default;
            sample = frame is null ? null : Encode(frame);
        }
        bool held = false;
        try
        {
            held = Acquire(mutex!); if (!held) return default;
            if (!HeaderMatches() || !OwnsSlot()) { Disconnect(true); return default; }
            var control = ReadControl();
            if (control is null) { Publish(null); return new(true, false, 0); }
            ulong nextHeartbeat = U64(control, 40);
            long now = Environment.TickCount64;
            if (nextHeartbeat != heartbeat) { heartbeat = nextHeartbeat; heartbeatChanged = now; }
            if (now - heartbeatChanged > 2000) { Publish(null); Disconnect(true); return default; }
            uint state = U32(control, 4), caps = U32(control, 32);
            bool echo = control.AsSpan(8, 16).SequenceEqual(instance);
            bool approved = state == 2 && echo && (caps & 1) != 0 && U64(control, 24) != 0 && nextHeartbeat != 0;
            bool supported = sample is null || ((U32(sample, 4) & 4) != 0 ? (caps & 2) != 0 : (caps & 4) != 0);
            if (sample is not null && (caps & 8) == 0)
                for (int i = 0; i < (frame!.Members?.Count ?? 0); i++) sample.AsSpan(464 - WriterOffset + i * 160 + 136, 16).Clear();
            // Re-read the control generation immediately before publication.
            var current = ReadControl();
            if (current is null || !current.AsSpan().SequenceEqual(control)) approved = false;
            if (sample is not null && approved && supported)
                BinaryPrimitives.WriteUInt64LittleEndian(sample.AsSpan(10544 - WriterOffset), U64(control, 24));
            Publish(approved && supported ? sample : null);
            return new(true, approved && supported, caps);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        { Disconnect(held); return default; }
        finally { if (held) Release(); }
    }

    [SupportedOSPlatform("windows")]
    private bool Connect()
    {
        long now = Environment.TickCount64;
        if (now < reconnectAt) return false;
        reconnectAt = now + 1000;
        for (int i = 0; i < 16; i++)
        {
            MemoryMappedFile? candidate = null; MemoryMappedViewAccessor? candidateView = null; Mutex? candidateMutex = null;
            bool held = false;
            try
            {
                string name = @"Local\NatterProxLink-v1-" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
                candidateMutex = Mutex.OpenExisting(name + "-writer");
                held = Acquire(candidateMutex); if (!held) continue;
                candidate = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite);
                candidateView = candidate.CreateViewAccessor(0, Bytes, MemoryMappedFileAccess.ReadWrite);
                var header = new byte[64]; candidateView.ReadArray(0, header, 0, header.Length);
                if (!ValidHeader(header, i)) continue;
                var occupant = new byte[16]; candidateView.ReadArray(72, occupant, 0, occupant.Length);
                if (!AllZero(occupant)) continue;
                mapping = candidate; view = candidateView; mutex = candidateMutex; slot = i;
                candidate = null; candidateView = null; candidateMutex = null;
                instance = RandomNumberGenerator.GetBytes(16); nonce = header.AsSpan(16, 16).ToArray();
                sequence = view.ReadUInt32(WriterOffset) & ~1u; tick = 0; heartbeat = 0; heartbeatChanged = now;
                Publish(null);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) { }
            finally
            {
                if (held) (candidateMutex ?? mutex)!.ReleaseMutex();
                candidateView?.Dispose(); candidate?.Dispose(); candidateMutex?.Dispose();
            }
        }
        return false;
    }

    private static bool Acquire(Mutex value)
    {
        try { return value.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }
    private void Release()
    {
        var old = heldMutex; heldMutex = null;
        if (old is not null) { old.ReleaseMutex(); old.Dispose(); }
        else mutex?.ReleaseMutex();
    }
    // A disconnected mapping can still have a held mutex until the caller's finally.
    private Mutex? heldMutex;
    private void Disconnect(bool ownsMutex)
    {
        view?.Dispose(); mapping?.Dispose(); view = null; mapping = null;
        if (mutex is not null) { if (ownsMutex) heldMutex = mutex; else mutex.Dispose(); mutex = null; }
        reconnectAt = Environment.TickCount64 + 1000;
    }
    private bool HeaderMatches()
    {
        var header = new byte[64]; view!.ReadArray(0, header, 0, header.Length);
        return ValidHeader(header, slot) && header.AsSpan(16, 16).SequenceEqual(nonce);
    }
    private static bool ValidHeader(byte[] header, int index) => header.AsSpan(0, 4).SequenceEqual("NPL1"u8)
        && U32(header, 4) == 1 && U32(header, 8) == Bytes && U32(header, 12) == index
        && !AllZero(header.AsSpan(16, 16)) && AllZero(header.AsSpan(32, 32));
    private bool OwnsSlot()
    {
        var id = new byte[16]; view!.ReadArray(72, id, 0, id.Length); return id.AsSpan().SequenceEqual(instance);
    }
    private byte[]? ReadControl()
    {
        uint before = view!.ReadUInt32(ControlOffset); if ((before & 1) != 0) return null;
        Thread.MemoryBarrier(); var bytes = new byte[48]; view.ReadArray(ControlOffset, bytes, 0, bytes.Length); Thread.MemoryBarrier();
        return before == view.ReadUInt32(ControlOffset) && U32(bytes, 0) == before && U32(bytes, 36) == 0
            && U32(bytes, 4) <= 4 && (U32(bytes, 32) & ~15u) == 0 ? bytes : null;
    }
    private void Publish(byte[]? sample)
    {
        byte[] bytes = sample ?? Metadata();
        if (++tick == 0) throw new InvalidOperationException("Game sample sequence exhausted.");
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(96 - WriterOffset), tick);
        view!.Write(WriterOffset, unchecked(sequence + 1)); Thread.MemoryBarrier();
        view.WriteArray(WriterOffset + 4, bytes, 4, bytes.Length - 4); Thread.MemoryBarrier();
        sequence = unchecked(sequence + 2); view.Write(WriterOffset, sequence);
    }
    private byte[] Metadata()
    {
        var b = new byte[WriterBytes]; instance.CopyTo(b, 72 - WriterOffset);
        Set32(b, 68, offerFlags);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(88 - WriterOffset), (uint)Environment.ProcessId);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(108 - WriterOffset), (ushort)game.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(110 - WriterOffset), (ushort)title.Length);
        game.CopyTo(b, 112 - WriterOffset); title.CopyTo(b, 208 - WriterOffset); return b;
    }
    private byte[] Encode(ProxFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame.Local);
        var b = Metadata(); uint flags = 1;
        if (frame.MatchId is not null)
        {
            if (frame.MatchId.Length is < 1 or > 128 || Regex.IsMatch(frame.MatchId, @"[\p{Cc}\p{Cf}\p{Zl}\p{Zp}]"))
                throw new ArgumentException("Use a stable game-session identifier.", nameof(frame));
            SHA256.HashData(Utf8.GetBytes(frame.MatchId)).CopyTo(b, 304 - WriterOffset); flags |= 2;
        }
        if (frame.Members is not null)
        {
            if (frame.Self <= 0 || frame.MatchId is null || frame.Members.Count > 63) throw new ArgumentException("Invalid identified roster.", nameof(frame));
            flags |= 4; Set32(b, 92, (uint)frame.Self); Set32(b, 104, (uint)frame.Members.Count);
            var ids = new HashSet<int> { frame.Self };
            for (int i = 0; i < frame.Members.Count; i++)
            {
                var player = frame.Members[i];
                if (player is null || player.Id <= 0 || !ids.Add(player.Id)) throw new ArgumentException("Player identifiers must be positive and unique.", nameof(frame));
                int offset = 464 + 160 * i; Set32(b, offset, (uint)player.Id); Pose(b, offset + 8, player.Pose);
            }
        }
        else if (frame.Self != 0) throw new ArgumentException("A self identifier requires an identified roster.", nameof(frame));
        Set32(b, 68, flags); LocalPose(b, frame.Local); offerFlags = flags & 6u; return b;
    }
    private static void LocalPose(byte[] b, ProxPose pose)
    {
        Validate(pose); Vectors(b, 336, pose); Text(b, 408, pose.Team); Text(b, 433, pose.Radio);
    }
    private static void Pose(byte[] b, int offset, ProxPose pose)
    {
        Validate(pose); Vectors(b, offset, pose); Text(b, offset + 72, pose.Team); Text(b, offset + 97, pose.Radio);
        Double(b, offset + 128, pose.Occlusion); Double(b, offset + 136, pose.Reverb);
    }
    private static void Vectors(byte[] b, int offset, ProxPose pose)
    {
        double[] values = [pose.Position.X, pose.Position.Y, pose.Position.Z, pose.Forward.X, pose.Forward.Y, pose.Forward.Z, pose.Up.X, pose.Up.Y, pose.Up.Z];
        for (int i = 0; i < values.Length; i++) Double(b, offset + 8 * i, values[i]);
    }
    private static void Validate(ProxPose pose)
    {
        ArgumentNullException.ThrowIfNull(pose);
        var p = pose.Position; var f = pose.Forward; var u = pose.Up;
        foreach (double value in new[] { p.X, p.Y, p.Z, f.X, f.Y, f.Z, u.X, u.Y, u.Z })
            if (!double.IsFinite(value) || Math.Abs(value) > 1_000_000) throw new ArgumentException("Use finite world coordinates in metres.");
        double fn = Math.Sqrt(f.X * f.X + f.Y * f.Y + f.Z * f.Z), un = Math.Sqrt(u.X * u.X + u.Y * u.Y + u.Z * u.Z);
        if (Math.Abs(fn - 1) > .01 || Math.Abs(un - 1) > .01 || Math.Abs(f.X * u.X + f.Y * u.Y + f.Z * u.Z) > .02)
            throw new ArgumentException("Forward and up must be perpendicular unit vectors.");
        if (!LabelPattern.IsMatch(pose.Team) || !LabelPattern.IsMatch(pose.Radio) || !double.IsFinite(pose.Occlusion)
            || !double.IsFinite(pose.Reverb) || pose.Occlusion is < 0 or > 1 || pose.Reverb is < 0 or > 1)
            throw new ArgumentException("Invalid game audio metadata.");
    }
    private static void Set32(byte[] b, int absolute, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(absolute - WriterOffset), value);
    private static void Double(byte[] b, int absolute, double value) => BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(absolute - WriterOffset), value);
    private static void Text(byte[] b, int absolute, string value) => Encoding.ASCII.GetBytes(value).CopyTo(b, absolute - WriterOffset);
    private static uint U32(byte[] b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(offset));
    private static ulong U64(byte[] b, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(offset));
    private static bool AllZero(ReadOnlySpan<byte> b) { foreach (byte value in b) if (value != 0) return false; return true; }
    private void Withdraw()
    {
        if (view is null || mutex is null) return;
        bool held = false;
        try { held = Acquire(mutex); if (held && HeaderMatches() && OwnsSlot()) Publish(null); }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
        finally { if (held) mutex.ReleaseMutex(); }
    }
    public void Dispose()
    {
        if (disposed) return; disposed = true; bool held = false;
        try
        {
            held = mutex is not null && Acquire(mutex);
            if (held && view is not null && HeaderMatches() && OwnsSlot())
            {
                view.Write(WriterOffset, unchecked(sequence + 1)); Thread.MemoryBarrier();
                var empty = new byte[WriterBytes - 4]; view.WriteArray(WriterOffset + 4, empty, 0, empty.Length);
                Thread.MemoryBarrier(); view.Write(WriterOffset, unchecked(sequence + 2));
            }
        }
        finally { if (held) mutex!.ReleaseMutex(); view?.Dispose(); mapping?.Dispose(); mutex?.Dispose(); heldMutex?.Dispose(); view = null; mapping = null; mutex = null; }
    }
}
