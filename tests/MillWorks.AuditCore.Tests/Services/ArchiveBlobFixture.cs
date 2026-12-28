using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace MillWorks.AuditCore.Tests.Services;

internal static class ArchiveBlobFixture
{
    public static readonly ETag Tag = new("\"fixture-etag\"");
    public static Response<BlobContentInfo> Uploaded() =>
        Response.FromValue(BlobsModelFactory.BlobContentInfo(eTag: Tag), null!);

    public static void Capture(Mock<BlobClient> client, Action<long>? size = null)
    {
        byte[]? stored = null;
        client.Setup(x => x.UploadAsync(It.IsAny<Stream>(), false, It.IsAny<CancellationToken>()))
            .Returns(async (Stream input, bool _, CancellationToken ct) =>
            {
                using var buffer = new MemoryStream();
                await input.CopyToAsync(buffer, ct);
                stored = buffer.ToArray();
                size?.Invoke(stored.LongLength);
                return Uploaded();
            });
        client.Setup(x => x.OpenReadAsync(It.Is<BlobOpenReadOptions>(o => o.Conditions.IfMatch == Tag),
            It.IsAny<CancellationToken>())).ReturnsAsync(() => new MemoryStream(stored!, writable: false));
    }
}
