using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;
using Solo.Api.Auth;
using Solo.Api.Files;
using Solo.Data;
using Solo.Data.Domain;
using Solo.Data.Entities;
using Solo.Shared.Dtos;

namespace Solo.Api.Controllers;

/// <summary>
/// File storage: the files extensions keep outside the database. Uploads come in
/// pieces (<see cref="FileLimits.PieceBytes"/>), so a proxy's body limit doesn't
/// apply to the whole and a dropped connection costs one piece.
/// </summary>
/// <remarks>
/// The project is in the body or on the row, never in the route, so the project
/// policies can't resolve it and every action checks access itself — each piece
/// too, since somebody can lose a project between two of them. A project the
/// caller isn't in answers as if it weren't there.
/// </remarks>
[Route("api/files")]
[Authorize]
public sealed class FilesController(
    SoloDbContext db,
    CurrentUserAccessor currentUser,
    FileStore store,
    FileReferences references,
    FileTickets tickets,
    TimeProvider time,
    ILogger<FilesController> logger) : ApiControllerBase
{
    private Guid UserId => currentUser.User!.Id;

    [HttpPost("uploads")]
    public async Task<ActionResult<FileUploadDto>> StartUpload(StartFileUploadRequest request, CancellationToken ct)
    {
        if (!await AllowsAsync(request.ProjectId, ProjectAccessLevel.Read, ct))
        {
            return NotFound();
        }
        if (!await AllowsAsync(request.ProjectId, ProjectAccessLevel.Write, ct))
        {
            return Forbid();
        }
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }
        if (!references.Accepts(request.ExtensionId))
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unknown extension",
                detail: $"No extension '{request.ExtensionId}' that stores files is running on this instance.");
        }
        if (!ValidName(request.Name))
        {
            return InvalidName();
        }
        if (request.Size > store.MaxFileBytes)
        {
            return Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Too large",
                detail: $"Files can be up to {store.MaxFileBytes / (1024 * 1024)} MB on this instance.");
        }
        if (!store.HasRoomFor(request.Size))
        {
            return NoRoom();
        }

        var upload = new FileUpload
        {
            ProjectId = request.ProjectId,
            ExtensionId = request.ExtensionId,
            Name = request.Name,
            Size = request.Size,
            UserId = UserId,
            CreatedAt = time.GetUtcNow(),
        };
        db.FileUploads.Add(upload);
        await db.SaveChangesAsync(ct);
        return ToDto(upload);
    }

    /// <summary>What is still missing, which is where an interrupted upload picks up.</summary>
    [HttpGet("uploads/{id:guid}")]
    public async Task<ActionResult<FileUploadDto>> GetUpload(Guid id, CancellationToken ct) =>
        await FindUploadAsync(id, ct) is not { } upload ? NotFound()
        : Unavailable() is { } unavailable ? unavailable
        : ToDto(upload);

    [HttpPut("uploads/{id:guid}/pieces/{piece:int}")]
    [RequestSizeLimit(FileLimits.PieceBytes)]
    public async Task<ActionResult<FilePieceDto>> PutPiece(Guid id, int piece, CancellationToken ct)
    {
        if (await FindUploadAsync(id, ct) is not { } upload || piece < 0 || piece >= FileStore.PieceCount(upload.Size))
        {
            return NotFound();
        }
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }

        var length = FileStore.PieceLength(upload.Size, piece);
        if (!store.HasRoomFor(length))
        {
            return NoRoom();
        }

        string? sha256;
        try
        {
            sha256 = await store.WritePieceAsync(id, piece, length, Request.Body, ct);
        }
        catch (DirectoryNotFoundException)
        {
            // The upload finished or was cancelled while this piece was on its way.
            return NotFound();
        }

        return sha256 is not null
            ? new FilePieceDto(piece, sha256)
            : Problem(statusCode: StatusCodes.Status400BadRequest, title: "Wrong length",
                detail: $"Piece {piece} of this upload is {length} bytes.");
    }

    /// <summary>
    /// Turns a finished upload into a stored file with the same id. Asking again
    /// answers with the same file, for a client whose first answer got lost, but
    /// only when it is the file that client means.
    /// </summary>
    [HttpPost("uploads/{id:guid}/complete")]
    public async Task<ActionResult<SoloFileDto>> Complete(Guid id, CompleteFileUploadRequest request, CancellationToken ct)
    {
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }
        if (await FindUploadAsync(id, ct) is not { } upload)
        {
            return await AlreadyCompletedAsync(id, request.Pieces, ct);
        }
        if (request.Pieces.Count != FileStore.PieceCount(upload.Size))
        {
            return WrongPieceCount();
        }

        // One at a time for each upload: a second one waits here, and then finds
        // the row gone and the file there. The project's row first, which is the
        // order deleting a project takes them in.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var project = await db.Database.SqlQuery<Guid>(
            $"""SELECT "Id" AS "Value" FROM "Projects" WHERE "Id" = {upload.ProjectId} FOR KEY SHARE""").ToListAsync(ct);
        var locked = await db.Database.SqlQuery<Guid>(
            $"""SELECT "Id" AS "Value" FROM "FileUploads" WHERE "Id" = {id} FOR UPDATE""").ToListAsync(ct);
        if (project.Count == 0 || locked.Count == 0)
        {
            await transaction.RollbackAsync(ct);
            return await AlreadyCompletedAsync(id, request.Pieces, ct);
        }

        var missing = FileStore.PieceCount(upload.Size) - store.HeldPieces(id, upload.Size).Count;
        if (missing > 0)
        {
            return Problem(statusCode: StatusCodes.Status409Conflict, title: "Upload not finished",
                detail: $"{missing} pieces have not arrived.");
        }
        // The pieces and the whole are on disk together for a moment.
        if (!store.HasRoomFor(upload.Size))
        {
            return NoRoom();
        }
        if (await store.AssembleAsync(id, upload.Size, request.Pieces, ct) is not { } assembled)
        {
            return OtherContent();
        }

        // The file is in place, so from here the client going away changes
        // nothing. File before row: a crash in between leaves a file with no
        // row, which finishing again replaces or the sweep clears, never a row
        // with no file.
        db.StoredFiles.Add(new StoredFile
        {
            Id = id,
            ProjectId = upload.ProjectId,
            ExtensionId = upload.ExtensionId,
            Name = upload.Name,
            ContentType = assembled.ContentType,
            Size = upload.Size,
            Sha256 = assembled.Sha256,
            UploadedBy = upload.UserId,
            UploadedAt = time.GetUtcNow(),
        });
        await db.SaveChangesAsync(CancellationToken.None);
        await db.FileUploads.Where(f => f.Id == id).ExecuteDeleteAsync(CancellationToken.None);
        await transaction.CommitAsync(CancellationToken.None);

        ClearPieces(id);
        return await CompletedAsync(id, CancellationToken.None) is { } stored ? stored : NotFound();
    }

    [HttpDelete("uploads/{id:guid}")]
    public async Task<IActionResult> CancelUpload(Guid id, CancellationToken ct)
    {
        // Their own upload is theirs to abandon, whether or not they still have the project.
        if (!await db.FileUploads.AnyAsync(f => f.Id == id && f.UserId == UserId, ct))
        {
            return NotFound();
        }
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }

        // Waits for one being finished, which then has no row left to delete.
        if (await db.FileUploads.Where(f => f.Id == id).ExecuteDeleteAsync(CancellationToken.None) > 0)
        {
            ClearPieces(id);
        }
        return NoContent();
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) =>
        await FindFileAsync(id, UserId, ct) is { } file ? Send(file, downloadName: null) : NotFound();

    /// <summary>An address the browser can download the file from by itself (see <see cref="FileTickets"/>).</summary>
    [HttpPost("{id:guid}/ticket")]
    public async Task<ActionResult<FileTicketDto>> IssueTicket(Guid id, FileTicketRequest request, CancellationToken ct)
    {
        if (await FindFileAsync(id, UserId, ct) is not { } file)
        {
            return NotFound();
        }
        if (request.Name is not null && !ValidName(request.Name))
        {
            return InvalidName();
        }
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }

        var (token, expiresAt) = tickets.Issue(id, UserId, request.Name ?? file.Name);
        Response.Headers.CacheControl = "no-store";
        return new FileTicketDto($"api/files/download/{token}", expiresAt);
    }

    [HttpGet("download/{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> Download(string token, CancellationToken ct) =>
        tickets.Redeem(token) is { } grant && await FindFileAsync(grant.FileId, grant.UserId, ct) is { } file
            ? Send(file, grant.Name)
            : NotFound();

    /// <summary>What Admin settings says about file storage.</summary>
    [HttpGet("storage")]
    [Authorize(Policy = AuthConstants.SuperAdminPolicy)]
    public async Task<FileStorageDto> Storage(CancellationToken ct) => new(
        store.Directory,
        store.Problem(),
        store.MaxFileBytes,
        await db.StoredFiles.CountAsync(ct),
        await db.StoredFiles.SumAsync(f => f.Size, ct),
        store.FreeBytes());

    private IActionResult Send(StoredFile file, string? downloadName)
    {
        if (Unavailable() is { } unavailable)
        {
            return unavailable;
        }
        if (store.OpenObject(file.Id) is not { } stream)
        {
            logger.LogError("Stored file {FileId} has a row but is not on disk.", file.Id);
            return Problem(statusCode: StatusCodes.Status404NotFound, title: "File missing",
                detail: "The instance has a record of this file, but not the file itself.");
        }

        // Kept by the browser but asked about each time: the answer is a 304
        // while the person still has the project, and nothing once they don't.
        Response.Headers.CacheControl = "private, no-cache";
        Response.Headers.ContentSecurityPolicy = SecurityHeaders.IsolationPolicy;
        return new FileStreamResult(stream, file.ContentType)
        {
            FileDownloadName = downloadName,
            EntityTag = new EntityTagHeaderValue($"\"{file.Sha256}\""),
            LastModified = file.UploadedAt,
            EnableRangeProcessing = true,
        };
    }

    /// <summary>The caller's own unfinished upload, while they can still write to its project.</summary>
    private async Task<FileUpload?> FindUploadAsync(Guid id, CancellationToken ct) =>
        await db.FileUploads.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id && f.UserId == UserId, ct) is { } upload
        && await AllowsAsync(upload.ProjectId, ProjectAccessLevel.Write, ct)
            ? upload
            : null;

    private async Task<StoredFile?> FindFileAsync(Guid id, Guid userId, CancellationToken ct) =>
        await db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct) is { } file
        // Reading never depends on being a super admin (AccessPolicy), so there is nothing to pass.
        && await ProjectAccessHandler.AllowsAsync(db, userId, false, file.ProjectId, ProjectAccessLevel.Read, ct)
            ? file
            : null;

    private async Task<SoloFileDto?> CompletedAsync(Guid id, CancellationToken ct) =>
        await FindFileAsync(id, UserId, ct) is { } file && file.UploadedBy == UserId
            ? new SoloFileDto(file.Id, file.ProjectId, file.Name, file.ContentType, file.Size, file.Sha256, file.UploadedBy, file.UploadedAt)
            : null;

    private async Task<ActionResult<SoloFileDto>> AlreadyCompletedAsync(Guid id, IReadOnlyList<string> pieces, CancellationToken ct)
    {
        if (await CompletedAsync(id, ct) is not { } file)
        {
            return NotFound();
        }
        if (pieces.Count != FileStore.PieceCount(file.Size))
        {
            return WrongPieceCount();
        }
        return await store.IsMadeOfAsync(id, file.Size, pieces, ct) ? file : OtherContent();
    }

    private void ClearPieces(Guid id)
    {
        try
        {
            store.RemoveUpload(id);
        }
        catch (IOException e)
        {
            // A piece sent twice can still be arriving. The sweep takes what is left.
            logger.LogDebug(e, "Upload {UploadId} was not fully cleared.", id);
        }
    }

    private Task<bool> AllowsAsync(Guid projectId, ProjectAccessLevel level, CancellationToken ct) =>
        ProjectAccessHandler.AllowsAsync(db, UserId, currentUser.IsSuperAdmin, projectId, level, ct);

    private FileUploadDto ToDto(FileUpload upload)
    {
        var held = store.HeldPieces(upload.Id, upload.Size);
        return new FileUploadDto(upload.Id, upload.Name, upload.Size, FileLimits.PieceBytes,
            Enumerable.Range(0, FileStore.PieceCount(upload.Size)).Where(n => !held.ContainsKey(n)).ToList(),
            held.Select(piece => new FilePieceDto(piece.Key, piece.Value)).ToList());
    }

    /// <summary>A name and not a path: it ends up as a file's name on somebody's computer.</summary>
    private static bool ValidName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim() is not ("." or "..") &&
        !name.Any(c => char.IsControl(c) || c is '/' or '\\');

    private ObjectResult InvalidName() => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid name",
        detail: "A file name can't be empty or contain slashes or control characters.");

    private ObjectResult WrongPieceCount() => Problem(statusCode: StatusCodes.Status400BadRequest, title: "Wrong pieces",
        detail: "Finishing an upload takes the hash of each of its pieces.");

    private ObjectResult OtherContent() => Problem(statusCode: StatusCodes.Status409Conflict, title: "Different content",
        detail: "Another version of this file was sent to the same upload. Upload it again.");

    private ObjectResult NoRoom() => Problem(statusCode: StatusCodes.Status507InsufficientStorage, title: "Storage is full",
        detail: "The instance's disk doesn't have enough free space for this file.");

    private ObjectResult? Unavailable() => store.IsAvailable ? null : Problem(
        statusCode: StatusCodes.Status503ServiceUnavailable, title: "File storage is unavailable",
        detail: store.IsConfigured
            ? "This instance's file storage has a problem. A super admin can see it in Admin settings."
            : "This instance has no file storage set up.");
}
