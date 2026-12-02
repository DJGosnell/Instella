using System.IO.Compression;
using Instella.Core.FileSystem;
using Instella.Core.Wire;
using Instella.Server.Data.Entities;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace Instella.Server.Services;

/// <summary>
/// Streams a full build as a ZIP archive straight into the response. Shared by the public
/// download route and the admin file route; neither access checks nor download counting happen here.
/// </summary>
public sealed class BuildArchiveService(ContentStorageService contentStorage)
{
    /// <summary>
    /// Writes <paramref name="build"/> (with <see cref="VersionBuild.Files"/> loaded) as
    /// <c>application/zip</c> named <paramref name="fileName"/>. Returns a 500 result, before any byte
    /// is written, when an entry path is unsafe or a blob is missing; otherwise an empty result after
    /// the archive has been written.
    /// </summary>
    public async Task<IActionResult> WriteZipAsync(HttpContext http, VersionBuild build, string fileName, CancellationToken ct)
    {
        // Every blob must exist before a single response byte is written: a ZIP that stops
        // half-way looks like a network error to the client. Entry names pass
        // through SafePath again, as defence in depth for rows older than upload validation.
        foreach (var file in build.Files)
        {
            if (!SafePath.TryNormalizeRelative(file.RelativePath, out var normalized, out _) || normalized != file.RelativePath)
                return new ObjectResult(new ApiError { Error = $"Build contains an unsafe path '{file.RelativePath}'" }) { StatusCode = 500 };
            if (!await contentStorage.ExistsAsync(file.ContentHash, ct))
                return new ObjectResult(new ApiError { Error = $"Content for '{file.RelativePath}' is missing from storage" }) { StatusCode = 500 };
        }

        // Stream the archive straight into the response; ZIP creation supports non-seekable output.
        // An entry's writer stream disposes synchronously and flushes its final deflate block
        // with a blocking Write, so this one response allows synchronous IO for that small tail.
        if (http.Features.Get<IHttpBodyControlFeature>() is { } bodyControl)
            bodyControl.AllowSynchronousIO = true;
        http.Response.ContentType = "application/zip";
        http.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        await using (var archive = await ZipArchive.CreateAsync(http.Response.Body, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct))
        {
            foreach (var file in build.Files)
            {
                await using var stream = await contentStorage.RetrieveAsync(file.ContentHash, ct)
                    ?? throw new InvalidOperationException($"Content for '{file.RelativePath}' disappeared during the download");
                var entry = archive.CreateEntry(file.RelativePath, CompressionLevel.Fastest);
                await using var entryStream = await entry.OpenAsync(ct);
                await stream.CopyToAsync(entryStream, ct);
            }
        }
        return new EmptyResult();
    }
}
