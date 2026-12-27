using System.Buffers.Binary;

namespace FlakeId.Tests;

/// <summary>
/// Checks files of IDs for repeats without loading them. Every thread writes its IDs in ascending order, so merging
/// the files shows a repeat as two equal neighbours. That takes a few kilobytes per file, whatever its size.
/// </summary>
public static class IdFiles
{
    public sealed record Result(long Count, long Repeated, long OutOfOrder);

    public static Result Check(IEnumerable<string> paths)
    {
        var readers = paths.Select(p => Read(p).GetEnumerator()).ToList();
        try
        {
            var queue = new PriorityQueue<IEnumerator<long>, long>();
            foreach (var reader in readers)
            {
                if (reader.MoveNext())
                {
                    queue.Enqueue(reader, reader.Current);
                }
            }

            var (count, repeated, outOfOrder, last) = (0L, 0L, 0L, -1L);
            while (queue.TryPeek(out var reader, out var id))
            {
                count++;
                repeated += id == last ? 1 : 0;
                last = id;
                if (!reader.MoveNext())
                {
                    queue.Dequeue();
                    continue;
                }

                outOfOrder += reader.Current > id ? 0 : 1;
                queue.DequeueEnqueue(reader, reader.Current);
            }

            return new Result(count, repeated, outOfOrder);
        }
        finally
        {
            readers.ForEach(r => r.Dispose());
        }
    }

    public static IEnumerable<long> Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var buffer = new byte[32 * 1024];
        while (true)
        {
            var length = file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            for (var i = 0; i + 8 <= length; i += 8) // A killed process can leave part of an ID at the end.
            {
                yield return BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(i));
            }

            if (length < buffer.Length)
            {
                yield break;
            }
        }
    }
}
