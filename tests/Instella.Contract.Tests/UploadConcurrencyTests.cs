using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Instella.Core.Wire;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Instella.Contract.Tests;

/// <summary>
/// Parallel upload sessions over an overlapping content set must leave every
/// stored file's reference count equal to the number of build files that reference it.
/// </summary>
public sealed class UploadConcurrencyTests
{
    private const string PackageId = "com.instella.concurrency";

    [Test]
    public async Task ParallelSessions_WithOverlappingContent_KeepReferenceCountsExact()
    {
        using var server = new ContractServer();
        var key = await server.SeedPackageAndKeyAsync(PackageId);
        var pool = Enumerable.Range(0, 8).Select(i => RandomNumberGenerator.GetBytes(512 + i)).ToArray();

        var sessions = Enumerable.Range(0, 20).Select(async i =>
        {
            using var client = server.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using var start = await client.PostAsJsonAsync($"{ApiRoutes.Prefix}/{ApiRoutes.UploadStart}",
                new StartUploadRequest { PackageId = PackageId, Version = $"1.0.{i}", Os = "windows", Arch = "x64" });
            await Assert.That(start.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await start.Content.ReadAsStringAsync());
            var session = (await start.Content.ReadFromJsonAsync<StartUploadResponse>())!.SessionId;

            // Five files per session drawn from the shared pool (sessions overlap heavily).
            for (var f = 0; f < 5; f++)
            {
                var content = pool[(i + f * 3) % pool.Length];
                var sha = Convert.ToHexStringLower(SHA256.HashData(content));
                using var file = await client.PostAsync($"{ApiRoutes.Prefix}/upload/{session}/file?path=f{f}.bin&sha256={sha}",
                    new ByteArrayContent(content));
                await Assert.That(file.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await file.Content.ReadAsStringAsync());
            }

            using var complete = await client.PostAsJsonAsync($"{ApiRoutes.Prefix}/upload/{session}/complete", new { });
            await Assert.That(complete.StatusCode).IsEqualTo(HttpStatusCode.OK).Because(await complete.Content.ReadAsStringAsync());
        });
        await Task.WhenAll(sessions);

        var counts = await server.QueryAsync(async db =>
        {
            var stored = await db.StoredFiles.Select(s => new { s.ContentHash, s.ReferenceCount }).ToListAsync();
            var referenced = await db.BuildFiles.GroupBy(b => b.ContentHash).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
            return stored.Select(s => (s.ContentHash, s.ReferenceCount, Actual: referenced.FirstOrDefault(r => r.Key == s.ContentHash)?.Count ?? 0)).ToList();
        });

        await Assert.That(counts).Count().IsEqualTo(pool.Length).Because("each content is stored once");
        await Assert.That(counts.Where(c => c.ReferenceCount != c.Actual)).IsEmpty().Because("ReferenceCount == COUNT(BuildFile) for every hash");
        await Assert.That(counts.Sum(c => c.ReferenceCount)).IsEqualTo(20 * 5);
    }
}
