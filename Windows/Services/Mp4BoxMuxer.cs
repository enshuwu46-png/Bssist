using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Bssist.Services;

/// <summary>
/// Lossless MP4 muxer for Windows: uses native pure-C# ISO-BMFF fMP4 multi-track muxing
/// (with optional FFmpeg passthrough if ffmpeg.exe is present on the machine).
/// </summary>
public static class Mp4BoxMuxer
{
    private readonly record struct BoxHeader(string Type, long Offset, long Size, int HeaderSize);

    public static async Task MuxVideoAndAudioAsync(
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken ct)
    {
        string? ffmpeg = FindFfmpegExecutable();
        if (ffmpeg is not null)
        {
            try
            {
                await MuxWithFfmpegAsync(ffmpeg, videoPath, audioPath, outputPath, ct);
                if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                    return;
            }
            catch
            {
                // Fallback to native pure-C# ISO-BMFF fMP4 muxer
            }
        }

        await Task.Run(() => MuxFragmentedMp4Native(videoPath, audioPath, outputPath, ct), ct);
    }

    public static string? FindFfmpegExecutable()
    {
        string local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, "ffmpeg.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }

    private static async Task MuxWithFfmpegAsync(
        string ffmpegPath,
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(audioPath);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("copy");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+faststart");
        psi.ArgumentList.Add(outputPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 FFmpeg");
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"FFmpeg 混流失败 ({proc.ExitCode})");
        }
    }

    // MARK: - Pure C# ISO-BMFF fMP4 Multi-Track Lossless Muxer

    private static void MuxFragmentedMp4Native(
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken ct)
    {
        using var vStream = new FileStream(videoPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        using var aStream = new FileStream(audioPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);

        var vBoxes = ReadTopLevelBoxes(vStream);
        var aBoxes = ReadTopLevelBoxes(aStream);

        var vFtyp = vBoxes.Find(b => b.Type == "ftyp");
        var vMoov = vBoxes.Find(b => b.Type == "moov");
        var aMoov = aBoxes.Find(b => b.Type == "moov");

        if (vMoov.Size == 0 || aMoov.Size == 0)
        {
            // If not standard fMP4, copy video stream directly
            File.Copy(videoPath, outputPath, overwrite: true);
            return;
        }

        byte[] ftypBytes = vFtyp.Size > 0
            ? ReadBoxBytes(vStream, vFtyp)
            : BuildDefaultFtyp();

        byte[] vMoovBytes = ReadBoxBytes(vStream, vMoov);
        byte[] aMoovBytes = ReadBoxBytes(aStream, aMoov);

        // Patch hev1 -> hvc1 inside video moov so Windows Media Player & QuickTime play HEVC natively
        PatchFourCc(vMoovBytes, "hev1"u8, "hvc1"u8);

        byte[] mergedMoov = MergeMoovBoxes(vMoovBytes, aMoovBytes);

        string tempOutput = Path.Combine(
            Path.GetDirectoryName(outputPath) ?? Path.GetTempPath(),
            $".{Guid.NewGuid():N}.muxing.mp4");

        try
        {
            using (var outStream = new FileStream(tempOutput, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
            {
                outStream.Write(ftypBytes);
                outStream.Write(mergedMoov);

                // Collect (moof, mdat) fragment pairs from video (Track 1) and audio (Track 2)
                var vFragments = CollectFragments(vBoxes);
                var aFragments = CollectFragments(aBoxes);
                int vTotal = Math.Max(1, vFragments.Count);
                int aTotal = Math.Max(1, aFragments.Count);

                uint seqNumber = 1;
                int vIdx = 0, aIdx = 0;
                byte[] copyBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(262144);
                try
                {
                    // Proportional interleaving keeps audio & video fragments co-located across large 4K/8K files
                    while (vIdx < vFragments.Count || aIdx < aFragments.Count)
                    {
                        ct.ThrowIfCancellationRequested();

                        bool takeVideo = vIdx < vFragments.Count && aIdx < aFragments.Count
                            ? ((double)vIdx / vTotal) <= ((double)aIdx / aTotal)
                            : vIdx < vFragments.Count;

                        if (takeVideo)
                        {
                            var (moof, mdat) = vFragments[vIdx++];
                            long newMoofOffset = outStream.Position;
                            byte[] moofBytes = ReadBoxBytes(vStream, moof);
                            PatchMoofHeader(moofBytes, seqNumber++, trackId: 1, oldMoofOffset: moof.Offset, newMoofOffset: newMoofOffset);
                            outStream.Write(moofBytes);
                            CopyStreamSlice(vStream, mdat.Offset, mdat.Size, outStream, copyBuffer);
                        }
                        else if (aIdx < aFragments.Count)
                        {
                            var (moof, mdat) = aFragments[aIdx++];
                            long newMoofOffset = outStream.Position;
                            byte[] moofBytes = ReadBoxBytes(aStream, moof);
                            PatchMoofHeader(moofBytes, seqNumber++, trackId: 2, oldMoofOffset: moof.Offset, newMoofOffset: newMoofOffset);
                            outStream.Write(moofBytes);
                            CopyStreamSlice(aStream, mdat.Offset, mdat.Size, outStream, copyBuffer);
                        }
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(copyBuffer);
                }

                outStream.Flush(flushToDisk: false);
            }

            File.Move(tempOutput, outputPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempOutput)) File.Delete(tempOutput); } catch { }
            throw;
        }
    }

    private static List<(BoxHeader Moof, BoxHeader Mdat)> CollectFragments(List<BoxHeader> boxes)
    {
        var result = new List<(BoxHeader, BoxHeader)>();
        for (int i = 0; i < boxes.Count - 1; i++)
        {
            if (boxes[i].Type == "moof")
            {
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    if (boxes[j].Type == "mdat")
                    {
                        result.Add((boxes[i], boxes[j]));
                        i = j;
                        break;
                    }
                    if (boxes[j].Type == "moof") break;
                }
            }
        }
        return result;
    }

    private static byte[] MergeMoovBoxes(byte[] vMoov, byte[] aMoov)
    {
        var vChildren = ParseChildBoxes(vMoov, 8, vMoov.Length);
        var aChildren = ParseChildBoxes(aMoov, 8, aMoov.Length);

        byte[]? aTrak = null;
        byte[]? aTrex = null;

        foreach (var child in aChildren)
        {
            if (child.Type == "trak")
            {
                aTrak = aMoov.AsSpan((int)child.Offset, (int)child.Size).ToArray();
                PatchTrakId(aTrak, 2);
            }
            else if (child.Type == "mvex")
            {
                var mvexChildren = ParseChildBoxes(aMoov, (int)child.Offset + child.HeaderSize, (int)(child.Offset + child.Size));
                foreach (var mc in mvexChildren)
                {
                    if (mc.Type == "trex")
                    {
                        aTrex = aMoov.AsSpan((int)mc.Offset, (int)mc.Size).ToArray();
                        if (aTrex.Length >= 16)
                        {
                            BinaryPrimitives.WriteUInt32BigEndian(aTrex.AsSpan(12, 4), 2);
                        }
                    }
                }
            }
        }

        if (aTrak is null) return vMoov;

        using var ms = new MemoryStream(vMoov.Length + aTrak.Length + 64);
        // Placeholder for moov header
        ms.Write(new byte[8]);

        foreach (var child in vChildren)
        {
            byte[] slice = vMoov.AsSpan((int)child.Offset, (int)child.Size).ToArray();
            if (child.Type == "mvhd")
            {
                // Set next_track_ID = 3 at the end of mvhd
                if (slice.Length >= 108)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(slice.AsSpan(slice.Length - 4, 4), 3);
                }
                ms.Write(slice);
            }
            else if (child.Type == "trak")
            {
                PatchTrakId(slice, 1);
                ms.Write(slice);
                ms.Write(aTrak);
            }
            else if (child.Type == "mvex" && aTrex is not null)
            {
                byte[] newMvex = new byte[slice.Length + aTrex.Length];
                Buffer.BlockCopy(slice, 0, newMvex, 0, slice.Length);
                Buffer.BlockCopy(aTrex, 0, newMvex, slice.Length, aTrex.Length);
                BinaryPrimitives.WriteUInt32BigEndian(newMvex.AsSpan(0, 4), (uint)newMvex.Length);
                ms.Write(newMvex);
            }
            else
            {
                ms.Write(slice);
            }
        }

        byte[] merged = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(merged.AsSpan(0, 4), (uint)merged.Length);
        Encoding.ASCII.GetBytes("moov").CopyTo(merged.AsSpan(4, 4));
        return merged;
    }

    private static void PatchTrakId(byte[] trakBytes, uint newTrackId)
    {
        var children = ParseChildBoxes(trakBytes, 8, trakBytes.Length);
        foreach (var c in children)
        {
            if (c.Type == "tkhd")
            {
                int verOffset = (int)c.Offset + c.HeaderSize;
                if (verOffset + 24 <= trakBytes.Length)
                {
                    byte version = trakBytes[verOffset];
                    int trackIdOffset = version == 1 ? verOffset + 20 : verOffset + 12;
                    if (trackIdOffset + 4 <= trakBytes.Length)
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(trakBytes.AsSpan(trackIdOffset, 4), newTrackId);
                    }
                }
            }
        }
    }

    private static void PatchMoofHeader(byte[] moofBytes, uint sequenceNumber, uint trackId, long oldMoofOffset, long newMoofOffset)
    {
        var children = ParseChildBoxes(moofBytes, 8, moofBytes.Length);
        foreach (var c in children)
        {
            if (c.Type == "mfhd")
            {
                int seqOffset = (int)c.Offset + c.HeaderSize + 4;
                if (seqOffset + 4 <= moofBytes.Length)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(moofBytes.AsSpan(seqOffset, 4), sequenceNumber);
                }
            }
            else if (c.Type == "traf")
            {
                var trafChildren = ParseChildBoxes(moofBytes, (int)c.Offset + c.HeaderSize, (int)(c.Offset + c.Size));
                foreach (var tc in trafChildren)
                {
                    if (tc.Type == "tfhd")
                    {
                        int flagsOffset = (int)tc.Offset + tc.HeaderSize;
                        int trackIdOffset = flagsOffset + 4;
                        if (trackIdOffset + 4 <= moofBytes.Length)
                        {
                            BinaryPrimitives.WriteUInt32BigEndian(moofBytes.AsSpan(trackIdOffset, 4), trackId);
                            int tfFlags = (moofBytes[flagsOffset + 1] << 16)
                                        | (moofBytes[flagsOffset + 2] << 8)
                                        | moofBytes[flagsOffset + 3];
                            if ((tfFlags & 0x000001) != 0 && trackIdOffset + 12 <= moofBytes.Length)
                            {
                                long oldBase = (long)BinaryPrimitives.ReadUInt64BigEndian(moofBytes.AsSpan(trackIdOffset + 4, 8));
                                long delta = oldBase - oldMoofOffset;
                                ulong newBase = (ulong)Math.Max(0, newMoofOffset + delta);
                                BinaryPrimitives.WriteUInt64BigEndian(moofBytes.AsSpan(trackIdOffset + 4, 8), newBase);
                            }
                        }
                    }
                }
            }
        }
    }

    private static void PatchFourCc(byte[] buffer, ReadOnlySpan<byte> target, ReadOnlySpan<byte> replacement)
    {
        for (int i = 0; i <= buffer.Length - 4; i++)
        {
            if (buffer[i] == target[0] &&
                buffer[i + 1] == target[1] &&
                buffer[i + 2] == target[2] &&
                buffer[i + 3] == target[3])
            {
                replacement.CopyTo(buffer.AsSpan(i, 4));
            }
        }
    }

    private static List<BoxHeader> ReadTopLevelBoxes(Stream stream)
    {
        var list = new List<BoxHeader>();
        long pos = 0;
        long len = stream.Length;
        Span<byte> hdr = stackalloc byte[16];

        while (pos + 8 <= len)
        {
            stream.Position = pos;
            int read = stream.Read(hdr[..8]);
            if (read < 8) break;

            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
            string type = Encoding.ASCII.GetString(hdr.Slice(4, 4));
            long boxSize = sz32;
            int hdrSize = 8;

            if (sz32 == 1)
            {
                if (stream.Read(hdr.Slice(8, 8)) < 8) break;
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
                hdrSize = 16;
            }
            else if (sz32 == 0)
            {
                boxSize = len - pos;
            }

            if (boxSize < hdrSize || pos + boxSize > len) break;
            list.Add(new BoxHeader(type, pos, boxSize, hdrSize));
            pos += boxSize;
        }
        return list;
    }

    private static List<BoxHeader> ParseChildBoxes(byte[] buffer, int start, int end)
    {
        var list = new List<BoxHeader>();
        int pos = start;
        while (pos + 8 <= end)
        {
            uint sz32 = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(buffer, pos + 4, 4);
            long boxSize = sz32;
            int hdrSize = 8;

            if (sz32 == 1 && pos + 16 <= end)
            {
                boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(pos + 8, 8));
                hdrSize = 16;
            }
            else if (sz32 == 0)
            {
                boxSize = end - pos;
            }

            if (boxSize < hdrSize || pos + boxSize > end) break;
            list.Add(new BoxHeader(type, pos, boxSize, hdrSize));
            pos += (int)boxSize;
        }
        return list;
    }

    private static byte[] ReadBoxBytes(Stream stream, BoxHeader box)
    {
        byte[] data = new byte[box.Size];
        stream.Position = box.Offset;
        stream.ReadExactly(data, 0, data.Length);
        return data;
    }

    private static void CopyStreamSlice(Stream src, long offset, long size, Stream dst, byte[] buffer)
    {
        src.Position = offset;
        long remaining = size;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int n = src.Read(buffer, 0, toRead);
            if (n <= 0) break;
            dst.Write(buffer, 0, n);
            remaining -= n;
        }
    }

    private static byte[] BuildDefaultFtyp()
    {
        byte[] ftyp = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(ftyp.AsSpan(0, 4), 24);
        Encoding.ASCII.GetBytes("ftypisom").CopyTo(ftyp.AsSpan(4, 8));
        BinaryPrimitives.WriteUInt32BigEndian(ftyp.AsSpan(12, 4), 512);
        Encoding.ASCII.GetBytes("isomiso6").CopyTo(ftyp.AsSpan(16, 8));
        return ftyp;
    }
}
