using HabilisTerminal.Core.FileSystem;

namespace HabilisTerminal.Core.Viewing;

/// <summary>F3 on a directory (SPEC §9): total size of the files below it. Links neither count nor are entered (issue #178).</summary>
public static class DirectorySize
{
    /// <summary>
    /// <see cref="Bytes"/>: a file with several hard links inside counts once when <see cref="CountLinksOnce"/> was on
    /// for the walk (#462), else once per name.
    /// </summary>
    public sealed record Result(long Bytes, int Files, int Folders, int Inaccessible);

    /// <summary>
    /// The <c>panels.folderSizesCountLinksOnce</c> setting (#462): a file with several names in a folder counts once in
    /// its size. Off: every name counts, as before. Taken by each walk when it starts.
    /// </summary>
    public static bool CountLinksOnce { get; set; } = true;

    /// <summary>
    /// The real size of a tree with hard links (#460). <see cref="Unique"/>: each file once, however many of its names
    /// are inside; <see cref="OnDisk"/>: the clusters those files hold (compression, sparse and tiny files make it
    /// differ); <see cref="Freed"/>: on disk, of the files whose every name is inside, which deleting the tree frees.
    /// <see cref="LinkedFiles"/> files have several names inside; <see cref="LinkedOutside"/> have a name outside too.
    /// <see cref="Unknown"/> files could not be asked and count as unique, with their size as on disk.
    /// </summary>
    public sealed record Details(long Unique, long OnDisk, long Freed, int LinkedFiles, int LinkedOutside, int Unknown, long AllNames);

    /// <summary>F3 on one folder: the totals and the <see cref="Details"/>; null details where the system cannot tell.</summary>
    public static (Result Totals, Details? Details) ComputeDetailed(string path, IProgress<Result>? progress = null, CancellationToken cancellationToken = default)
    {
        var walk = new Walk(path, detailed: true);
        walk.Run(progress, cancellationToken: cancellationToken);
        return (walk.Totals, walk.Details);
    }

    /// <summary>Walks the tree; <paramref name="progress"/> gets the running totals after each folder.</summary>
    public static Result Compute(string path, IProgress<Result>? progress = null, CancellationToken cancellationToken = default)
    {
        var walk = new Walk(path);
        walk.Run(progress, cancellationToken: cancellationToken);
        return walk.Totals;
    }

    /// <summary>
    /// A count that can stop between folders and continue later from where it stopped: it keeps the folders still
    /// to read and the totals so far. Not thread-safe; one thread runs it at a time.
    /// </summary>
    public sealed class Walk
    {
        private static readonly EnumerationOptions Options = new() { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };

        private readonly Stack<string> _pending = new();
        private long _bytes;
        private int _files, _folders, _inaccessible;

        // Detailed (#460): sizes of files with one name, and the files with several, by id. Links once (#462): the
        // same tracking, for the unique size in the totals.
        private readonly bool _detailed;
        private readonly bool _linksOnce;
        private long _unique;
        private readonly Dictionary<long, Linked> _linked = [];
        private long _single, _singleOnDisk;
        private int _unknown, _asked;

        public Walk(string path, bool detailed = false, bool? linksOnce = null)
        {
            _detailed = detailed;
            _linksOnce = linksOnce ?? CountLinksOnce;
            // Gone or shut since the panel listed it (issue #235, a crash of the folder sizes thread): counted as one
            // folder that could not be read.
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _inaccessible = 1;
                return;
            }

            // A link counted by itself holds nothing of its own.
            if (!IsLink(path, attributes))
            {
                _pending.Push(path);
            }
        }

        public bool IsDone => _pending.Count == 0;

        public Result Totals => new(_linksOnce ? _unique : _bytes, _files, _folders, _inaccessible);

        /// <summary>For a detailed walk where at least one file could be asked (or there are none); else null.</summary>
        public Details? Details
        {
            get
            {
                if (!_detailed || (_asked == 0 && _files > 0))
                {
                    return null;
                }

                long unique = _single, onDisk = _singleOnDisk, freed = _singleOnDisk;
                var outside = 0;
                foreach (var file in _linked.Values)
                {
                    unique += file.Size;
                    onDisk += file.Allocated;
                    if (file.Seen >= file.Links)
                    {
                        freed += file.Allocated;
                    }
                    else
                    {
                        outside++;
                    }
                }

                return new Details(unique, onDisk, freed, _linked.Values.Count(f => f.Seen > 1), outside, _unknown, _bytes);
            }
        }

        /// <summary>
        /// Reads folders until the tree is done (true) or <paramref name="pause"/>, asked after each folder, says to
        /// stop (false; <see cref="Run"/> again continues). Cancellation throws and leaves the walk where it was.
        /// </summary>
        public bool Run(IProgress<Result>? progress = null, Func<bool>? pause = null, CancellationToken cancellationToken = default)
        {
            while (_pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ReadNext();
                progress?.Report(Totals);
                if (_pending.Count > 0 && pause?.Invoke() == true)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>A cloud folder is a reparse point too, but its files are its own: it counts.</summary>
        private static bool IsLink(string path, FileAttributes attributes) =>
            (attributes & FileAttributes.ReparsePoint) != 0 && LinkInfo.KindOf(Interop.NativeFile.ReparseTag(path)) != LinkKind.None;

        private void ReadNext()
        {
            var directory = _pending.Pop();
            try
            {
                foreach (var info in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Options))
                {
                    if (IsLink(info.FullName, info.Attributes))
                    {
                        continue;
                    }

                    if (info is FileInfo file)
                    {
                        _bytes += file.Length;
                        _files++;
                        if (_detailed || _linksOnce)
                        {
                            AddDetails(file);
                        }
                    }
                    else
                    {
                        _folders++;
                        _pending.Push(info.FullName);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _inaccessible++;
            }
        }

        private void AddDetails(FileInfo file)
        {
            if (Interop.NativeFile.Stat(file.FullName) is not { } stat)
            {
                _unknown++;
                _unique += file.Length;
                _single += file.Length;
                _singleOnDisk += file.Length;
                return;
            }

            _asked++;
            if (stat.Links <= 1)
            {
                _unique += file.Length;
                _single += file.Length;
                _singleOnDisk += stat.Allocated;
            }
            else if (_linked.TryGetValue(stat.Id, out var known))
            {
                known.Seen++;
            }
            else
            {
                _unique += file.Length;
                _linked[stat.Id] = new Linked(file.Length, stat.Allocated, stat.Links);
            }
        }

        private sealed class Linked(long size, long allocated, int links)
        {
            public long Size { get; } = size;

            public long Allocated { get; } = allocated;

            public int Links { get; } = links;

            public int Seen { get; set; } = 1;
        }
    }
}
