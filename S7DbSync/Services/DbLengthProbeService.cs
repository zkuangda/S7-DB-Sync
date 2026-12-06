using System;
using System.Threading;
using System.Threading.Tasks;
using S7DbSync.Drivers;

namespace S7DbSync.Services;

/// <summary>
/// Automatic DB byte-length probe using exponential doubling (64 -> 128 -> ... -> 65536)
/// followed by binary search to pinpoint exact DB size in ~10 single-byte reads.
/// </summary>
public sealed class DbLengthProbeService
{
    public const int InitialProbeStep = 64;
    public const int MaxProbeLength = 65536;

    public async Task<int> ProbeLengthAsync(
        IS7RawClient client,
        int dbNumber,
        Action<string>? log = null,
        CancellationToken ct = default)
    {
        int probes = 0;

        async Task<bool> ByteExistsAtLengthAsync(int length)
        {
            if (length <= 0) return true;
            probes++;
            try
            {
                byte[] b = await client.ReadBytesAsync(dbNumber, length - 1, 1, ct);
                return b != null && b.Length == 1;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        // Phase 1: Exponential doubling to find [low, high] where low exists and high does not
        int low = 0;
        int high = InitialProbeStep;

        while (high <= MaxProbeLength)
        {
            ct.ThrowIfCancellationRequested();
            bool ok = await ByteExistsAtLengthAsync(high);
            if (ok)
            {
                low = high;
                if (high == MaxProbeLength)
                {
                    log?.Invoke($"DB{dbNumber} 长度探针达到上限 {MaxProbeLength} 字节（共探测 {probes} 次）。");
                    return MaxProbeLength;
                }
                high = Math.Min(high * 2, MaxProbeLength);
            }
            else
            {
                break;
            }
        }

        // Exact length lies in [low, high - 1]
        int lo = low;
        int hi = high - 1;

        // Phase 2: Binary search in [lo, hi]
        while (lo < hi)
        {
            ct.ThrowIfCancellationRequested();
            int mid = lo + (hi - lo + 1) / 2;
            if (await ByteExistsAtLengthAsync(mid))
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        log?.Invoke($"DB{dbNumber} 长度探针锁定精确字节数：{lo} 字节（共交互 {probes} 次）。");
        return lo;
    }
}
