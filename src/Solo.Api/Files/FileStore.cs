using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Solo.Api.Controllers;
using Solo.Shared.Dtos;

namespace Solo.Api.Files;

/// <summary>
/// The folder stored files live in, and the only thing that touches it.
/// </summary>
/// <remarks>
/// <code>
/// .solo-files            the marker: which instance the folder belongs to
/// uploads/&lt;id&gt;/&lt;n&gt;       the pieces of an unfinished upload
/// objects/ab/&lt;id&gt;        finished files, never modified
/// trash/&lt;id&gt;             files no row points at, kept a while
/// </code>
///
/// <para>Paths are built from ids and numbers alone. A name somebody chose is
/// never part of one, so there is nothing in one to escape with.</para>
///
/// <para>A piece is a file of its own rather than a stretch of one large file.
/// Its presence is what says it arrived, so no record of that can disagree with
/// the disk after a crash, and a piece that turns up again late, after the
/// upload finished, has no finished file to write into. It ends in its own
/// SHA-256, so whoever resumes the upload can tell whether the file they have is
/// the one it was started with.</para>
///
/// <para>Only what is named as this class names things is ever deleted.</para>
/// </remarks>
public sealed class FileStore(IOptions<FileStorageOptions> options, ILogger<FileStore> logger)
{
    public const string MarkerName = ".solo-files";

    private readonly FileStorageOptions _options = options.Value;
    private Guid? _instanceMarker;
    private string? _startupProblem = "File storage has not started.";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.Directory);

    public bool IsAvailable => IsConfigured && Problem() is null;

    public long MaxFileBytes => _options.MaxFileBytes;

    public string? Directory => IsConfigured ? _options.Directory : null;

    private string Root => _options.Directory!;
    private string UploadsRoot => Path.Combine(Root, "uploads");
    private string ObjectsRoot => Path.Combine(Root, "objects");
    private string TrashRoot => Path.Combine(Root, "trash");
    private string MarkerPath => Path.Combine(Root, MarkerName);
    private string UploadPath(Guid id) => Path.Combine(UploadsRoot, id.ToString("N"));
    private string TrashPath(Guid id) => Path.Combine(TrashRoot, id.ToString("N"));

    private string ObjectPath(Guid id)
    {
        // The last two digits: ids are version 7, whose first ones are the
        // clock's and would put a year's files in the same few folders.
        var name = id.ToString("N");
        return Path.Combine(ObjectsRoot, name[^2..], name);
    }

    // ------------------------------------------------------------------ setup

    /// <summary>
    /// Matches the folder against the id this instance's database has for it.
    /// <paramref name="adopt"/> records a new id, and is called only for an
    /// instance that has none yet and a folder that has none either.
    /// </summary>
    /// <remarks>
    /// Failing is a state, not an exception: the instance runs without file
    /// storage and says why, as it does without a theme it can't read.
    /// </remarks>
    public async Task StartAsync(Guid? marker, Func<Guid, Task> adopt)
    {
        if (!IsConfigured)
        {
            return;
        }

        try
        {
            if (marker is null)
            {
                System.IO.Directory.CreateDirectory(Root);
                if (File.Exists(MarkerPath))
                {
                    _startupProblem =
                        $"{Root} already belongs to another Solo instance or database, so it is left alone. " +
                        "Use an empty folder.";
                    logger.LogError("File storage is unavailable. {Problem}", _startupProblem);
                    return;
                }

                // Whatever is in these already isn't this instance's, and the
                // sweep would take a file with no row for one nothing uses.
                if (new[] { UploadsRoot, ObjectsRoot, TrashRoot }.FirstOrDefault(HasContent) is { } taken)
                {
                    _startupProblem = $"{taken} already has files in it, which are not this instance's. Use an empty folder.";
                    logger.LogError("File storage is unavailable. {Problem}", _startupProblem);
                    return;
                }

                // The database first: a crash in between leaves an instance that
                // says which marker it is missing, not a folder nobody claims.
                var id = Guid.NewGuid();
                await adopt(id);
                await File.WriteAllTextAsync(MarkerPath, id.ToString());
                marker = id;
            }

            _instanceMarker = marker;
            _startupProblem = null;
            if (Problem() is { } problem)
            {
                logger.LogError("File storage is unavailable. {Problem}", problem);
                return;
            }

            CreateFolders();

            // Readable is not writable, which is what a host path owned by
            // somebody else usually turns out to be.
            var probe = Path.Combine(UploadsRoot, $".probe-{Guid.NewGuid():N}");
            await File.WriteAllTextAsync(probe, string.Empty);
            File.Delete(probe);
            logger.LogInformation("File storage is in {Directory}.", Root);
        }
        catch (Exception e)
        {
            _startupProblem = e is UnauthorizedAccessException or IOException
                ? $"{Root} can't be written to: {e.Message} It has to be writable by the user Solo runs as."
                : $"File storage could not start: {e.Message}";
            logger.LogError(e, "File storage is unavailable. {Problem}", _startupProblem);
        }
    }

    /// <summary>
    /// The folders everything goes in. Also asked for by the sweep: somebody who puts
    /// the marker into an empty folder, as <see cref="Problem"/> says to, does it while
    /// the instance runs.
    /// </summary>
    public void CreateFolders()
    {
        foreach (var folder in new[] { UploadsRoot, ObjectsRoot, TrashRoot })
        {
            System.IO.Directory.CreateDirectory(folder);
        }
    }

    /// <summary>
    /// Why the folder can't be used, or null when it can. Reads the marker every
    /// time, since a volume can go away under a running instance, and an empty
    /// folder where files used to be must not be mistaken for one with none.
    /// </summary>
    public string? Problem()
    {
        if (!IsConfigured || _startupProblem is not null)
        {
            return IsConfigured ? _startupProblem : null;
        }

        string text;
        try
        {
            text = File.ReadAllText(MarkerPath).Trim();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return $"{Root} has no {MarkerName} file, so it is not the folder this instance used before. " +
                   "Check that its volume is mounted. To use this folder anyway, create that file in it " +
                   $"with this text: {_instanceMarker}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"{Root} can't be read: {e.Message}";
        }

        return Guid.TryParse(text, out var found) && found == _instanceMarker
            ? null
            : $"{Root} belongs to another Solo instance or database, so it is left alone. " +
              $"The {MarkerName} file of this instance's folder says {_instanceMarker}.";
    }

    /// <summary>Free space on the folder's disk, or null when it can't be told.</summary>
    public long? FreeBytes()
    {
        try
        {
            return IsConfigured ? new DriveInfo(Path.GetFullPath(Root)).AvailableFreeSpace : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Whether this much more would still leave the disk the room it has to keep.</summary>
    public bool HasRoomFor(long bytes) => FreeBytes() is not { } free || free - bytes >= _options.MinimumFreeBytes;

    // ---------------------------------------------------------------- uploads

    public static int PieceCount(long size) => checked((int)((size + FileLimits.PieceBytes - 1) / FileLimits.PieceBytes));

    public static int PieceLength(long size, int piece) =>
        (int)Math.Min(FileLimits.PieceBytes, size - (long)piece * FileLimits.PieceBytes);

    /// <summary>The pieces of an upload that have arrived, by number, with the SHA-256 of each.</summary>
    public IReadOnlyDictionary<int, string> HeldPieces(Guid uploadId, long size)
    {
        var held = new SortedDictionary<int, string>();
        var folder = UploadPath(uploadId);
        if (!System.IO.Directory.Exists(folder))
        {
            return held;
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        for (var n = 0; n < PieceCount(size); n++)
        {
            try
            {
                using var piece = File.OpenHandle(PiecePath(folder, n), share: FileShare.Read | FileShare.Delete);
                if (RandomAccess.Read(piece, digest, PieceLength(size, n)) == digest.Length)
                {
                    held[n] = Convert.ToHexStringLower(digest);
                }
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Not here yet, or the upload finished meanwhile.
            }
        }
        return held;
    }

    private static string PiecePath(string folder, int piece) =>
        Path.Combine(folder, piece.ToString(CultureInfo.InvariantCulture));

    /// <summary>Stores a piece, and returns its SHA-256, or null when the body wasn't exactly <paramref name="length"/> bytes.</summary>
    public async Task<string?> WritePieceAsync(Guid uploadId, int piece, int length, Stream body, CancellationToken ct)
    {
        var folder = UploadPath(uploadId);
        var path = PiecePath(folder, piece);
        System.IO.Directory.CreateDirectory(folder);

        // Written beside its place and then moved there, so a piece that is
        // there is whole, and two copies arriving together don't mix.
        var partial = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            long written = 0;
            var digest = new byte[SHA256.HashSizeInBytes];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var file = Create(partial))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                try
                {
                    int read;
                    while ((read = await body.ReadAsync(buffer, ct)) > 0)
                    {
                        written += read;
                        if (written > length)
                        {
                            return null;
                        }
                        hash.AppendData(buffer, 0, read);
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    hash.GetHashAndReset(digest);
                    await file.WriteAsync(digest, ct);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (written != length)
            {
                return null;
            }

            File.Move(partial, path, overwrite: true);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            Discard(partial);
        }
    }

    /// <summary>
    /// Joins an upload's pieces into the finished file and puts it in its place.
    /// Returns null, and leaves everything as it was, when a piece isn't the one
    /// <paramref name="pieces"/> says. The caller makes sure it is alone in
    /// finishing this upload.
    /// </summary>
    /// <remarks>
    /// Checked on the bytes being joined and not on the pieces beforehand: one
    /// can be replaced at any moment by somebody else carrying on the upload.
    /// </remarks>
    public async Task<(string Sha256, string ContentType)?> AssembleAsync(
        Guid uploadId, long size, IReadOnlyList<string> pieces, CancellationToken ct)
    {
        var folder = UploadPath(uploadId);
        var partial = Path.Combine(folder, $"whole.{Guid.NewGuid():N}.part");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var pieceHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[16];
        var headLength = 0;
        try
        {
            await using (var whole = Create(partial))
            {
                var buffer = ArrayPool<byte>.Shared.Rent(1024 * 1024);
                try
                {
                    for (var n = 0; n < PieceCount(size); n++)
                    {
                        await using var piece = OpenRead(PiecePath(folder, n));
                        // Not to the end, which is the piece's own hash.
                        var left = PieceLength(size, n);
                        int read;
                        while ((read = await piece.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, left)), ct)) > 0)
                        {
                            left -= read;
                            if (headLength < head.Length)
                            {
                                var take = Math.Min(read, head.Length - headLength);
                                buffer.AsSpan(0, take).CopyTo(head.AsSpan(headLength));
                                headLength += take;
                            }
                            hash.AppendData(buffer, 0, read);
                            pieceHash.AppendData(buffer, 0, read);
                            await whole.WriteAsync(buffer.AsMemory(0, read), ct);
                        }
                        if (!IsHash(pieceHash.GetHashAndReset(), pieces[n]))
                        {
                            return null;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                if (whole.Length != size)
                {
                    throw new IOException($"The pieces of upload {uploadId} add up to {whole.Length} bytes, not {size}.");
                }

                // On the disk before a row says it is: the database syncs its
                // commit, and a power cut must not leave it pointing at nothing.
                whole.Flush(flushToDisk: true);
            }

            var target = ObjectPath(uploadId);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(partial, target, overwrite: true);
        }
        finally
        {
            Discard(partial);
        }

        return (Convert.ToHexStringLower(hash.GetHashAndReset()), Sniff(head.AsSpan(0, headLength)));
    }

    /// <summary>Whether a finished file is made of these pieces.</summary>
    public async Task<bool> IsMadeOfAsync(Guid id, long size, IReadOnlyList<string> pieces, CancellationToken ct)
    {
        await using var file = OpenObject(id);
        if (file is null || file.Length != size)
        {
            return false;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(FileLimits.PieceBytes);
        try
        {
            for (var n = 0; n < PieceCount(size); n++)
            {
                var piece = buffer.AsMemory(0, PieceLength(size, n));
                await file.ReadExactlyAsync(piece, ct);
                if (!IsHash(SHA256.HashData(piece.Span), pieces[n]))
                {
                    return false;
                }
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsHash(byte[] hash, string hex) =>
        string.Equals(Convert.ToHexString(hash), hex, StringComparison.OrdinalIgnoreCase);

    public void RemoveUpload(Guid uploadId)
    {
        var folder = UploadPath(uploadId);
        if (System.IO.Directory.Exists(folder))
        {
            System.IO.Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>The ids of uploads on disk that nothing has been written to since.</summary>
    public IReadOnlyList<Guid> IdleUploads(DateTimeOffset since) =>
        System.IO.Directory.EnumerateDirectories(UploadsRoot)
            // A folder's own time moves as pieces are added to it.
            .Where(path => System.IO.Directory.GetLastWriteTimeUtc(path) < since.UtcDateTime)
            .Select(IdOf).OfType<Guid>().ToList();

    /// <summary>
    /// Whether that still holds for one of them. The sweep takes its time over
    /// a list, and somebody may be carrying one on by the time it gets there.
    /// </summary>
    public bool IsIdle(Guid uploadId, DateTimeOffset since) =>
        System.IO.Directory.GetLastWriteTimeUtc(UploadPath(uploadId)) < since.UtcDateTime;

    public bool HasUpload(Guid uploadId) => System.IO.Directory.Exists(UploadPath(uploadId));

    // --------------------------------------------------------- finished files

    /// <summary>
    /// The file, or null when it isn't on disk. One that is only in the trash is
    /// put back: a row pointing at it is what a database restored from before
    /// the file was deleted looks like.
    /// </summary>
    public FileStream? OpenObject(Guid id)
    {
        var path = ObjectPath(id);
        try
        {
            return OpenRead(path);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            if (!File.Exists(TrashPath(id)))
            {
                return null;
            }
        }

        PutBack(id);
        return OpenRead(path);
    }

    public IReadOnlyList<Guid> Trashed() =>
        System.IO.Directory.EnumerateFiles(TrashRoot).Select(IdOf).OfType<Guid>().ToList();

    public void PutBack(Guid id)
    {
        var path = ObjectPath(id);
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(TrashPath(id), path);
            logger.LogWarning("Stored file {FileId} was in the trash but is in use; put it back.", id);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Somebody else asked for it at the same moment and moved it first.
        }
    }

    /// <summary>The ids of finished files last written before a moment.</summary>
    public IReadOnlyList<Guid> ObjectsBefore(DateTimeOffset before) =>
        System.IO.Directory.EnumerateDirectories(ObjectsRoot)
            .SelectMany(System.IO.Directory.EnumerateFiles)
            .Where(path => File.GetLastWriteTimeUtc(path) < before.UtcDateTime)
            .Select(IdOf).OfType<Guid>().ToList();

    public void MoveToTrash(Guid id, DateTimeOffset now)
    {
        File.Move(ObjectPath(id), TrashPath(id), overwrite: true);
        // When it got here, which is what its time in the trash counts from.
        File.SetLastWriteTimeUtc(TrashPath(id), now.UtcDateTime);
    }

    public int EmptyTrash(DateTimeOffset before)
    {
        var removed = 0;
        foreach (var path in System.IO.Directory.EnumerateFiles(TrashRoot)
                     .Where(path => IdOf(path) is not null && File.GetLastWriteTimeUtc(path) < before.UtcDateTime).ToList())
        {
            File.Delete(path);
            removed++;
        }
        return removed;
    }

    // ---------------------------------------------------------------- helpers

    private static bool HasContent(string folder) =>
        System.IO.Directory.Exists(folder) && System.IO.Directory.EnumerateFileSystemEntries(folder).Any();

    /// <summary>Its folder may be gone as well, when the upload finished or was cancelled meanwhile.</summary>
    private static void Discard(string partial)
    {
        if (File.Exists(partial))
        {
            File.Delete(partial);
        }
    }

    private static FileStream Create(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Options = FileOptions.Asynchronous,
        });

    private static FileStream OpenRead(string path) =>
        new(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            // Delete too, so the sweep can move a file somebody is reading.
            Share = FileShare.Read | FileShare.Delete,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });

    private static Guid? IdOf(string path) =>
        Guid.TryParseExact(Path.GetFileName(path), "N", out var id) ? id : null;

    /// <summary>
    /// What a browser may be told a file is. Only pictures it shows safely are
    /// named; everything else, an SVG or a page included, is just bytes.
    /// </summary>
    private static string Sniff(ReadOnlySpan<byte> head)
    {
        foreach (var type in new[] { "image/png", "image/jpeg", "image/webp" })
        {
            if (ImagesController.LooksLike(type, head))
            {
                return type;
            }
        }
        return "application/octet-stream";
    }
}
