using Emenda.Common.Oss;
using Emenda.Host.Services.Images;
using Emenda.TestFixtures;
using ImageMagick;
using Moq;
using System.Security.Cryptography;

namespace Emenda.Service.Tests;

public sealed class ImageVariantTests
{
    [Theory]
    [InlineData(null, "full")]
    [InlineData("", "full")]
    [InlineData("FULL", "full")]
    [InlineData("large", "full")]
    [InlineData("Medium", "medium")]
    [InlineData("small", "small")]
    [InlineData(" thumbnail ", "thumbnail")]
    [InlineData("huge", null)]
    [InlineData("../x", null)]
    [InlineData("small/../../x", null)]
    public void SizeVocabularyIsClosed(string? requested, string? expected) => Assert.Equal(expected, ImageVariants.Normalize(requested));

    [Fact]
    public async Task MissingManagedThumbnailUsesTheVerifiedOriginalWithoutWritingNewVersions()
    {
        using var image = RasterFixture.Create(300, 200);
        var original = image.ToByteArray(MagickFormat.Png);
        var row = new ManagedLegacyImageStore.Entry
        {
            Path = $"emenda-image:{Guid.NewGuid():N}",
            MediaType = "image/png",
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(original))
        };
        var storage = new Mock<IOssService>(MockBehavior.Strict);
        storage.Setup(s => s.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => path == row.ObjectKey ? new MemoryStream(original) : null);
        var thumbnail = await ManagedLegacyImageStore.ReadVariantAsync(storage.Object, row, "thumbnail", default);
        using var decoded = new MagickImage(thumbnail);
        Assert.Equal(MagickFormat.Jpeg, decoded.Format);
        Assert.Equal(200u, decoded.Width);
        row.Sha256 = new string('0', 64);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ManagedLegacyImageStore.ReadVariantAsync(storage.Object, row, "thumbnail", default));
    }

    [Fact]
    public void RenderIsUprightBoundedAndNeverEnlarges()
    {
        using var tall = RasterFixture.Create(1000, 3000);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)6); // stored 1000 x 3000, displayed as 3000 x 1000
        tall.SetProfile(exif);
        tall.Orientation = Orientation.RightTop;
        var photo = tall.ToByteArray(MagickFormat.Png);
        using (var check = new MagickImage(photo)) Assert.Equal(Orientation.RightTop, check.Orientation);
        var rendered = ImageVariants.Render(photo);
        Assert.Equal(["medium", "small", "thumbnail"], rendered.Keys.ToArray());
        foreach (var (size, max) in ImageVariants.Sizes)
        {
            Assert.True(rendered[size].AsSpan().StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }));
            using var decoded = new MagickImage(rendered[size]);
            Assert.Equal((uint)max, decoded.Width);
            Assert.InRange(decoded.Height, (uint)(max / 3), (uint)(max / 3) + 1);
            Assert.Equal(Orientation.Undefined, decoded.Orientation);
        }

        using var small = RasterFixture.Create(150, 90);
        small.Alpha(AlphaAction.Transparent);
        foreach (var bytes in ImageVariants.Render(small.ToByteArray(MagickFormat.Png)).Values)
        {
            using var decoded = new MagickImage(bytes);
            Assert.Equal(150u, decoded.Width);
            Assert.Equal(90u, decoded.Height);
            // Transparency is flattened on white, not black.
            Assert.True(decoded.GetPixels().GetPixel(10, 10).ToColor()!.R > 240);
        }
    }

    private sealed class NonSeekable(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task BoundedReadsCheckDeclaredAndActualLengthsAndRespectCancellation()
    {
        byte[] bytes = [10, 20, 30];
        Assert.Equal(bytes, await ImageBytes.ReadAsync(new NonSeekable(bytes), 3, default));
        Assert.Null(await ImageBytes.ReadAsync(new NonSeekable(bytes), 2, default));
        Assert.Equal(bytes, await ImageBytes.ReadAsync(new NonSeekable(bytes), 3, default, 3));
        Assert.Null(await ImageBytes.ReadAsync(new NonSeekable(bytes), 3, default, 2));
        await Assert.ThrowsAsync<EndOfStreamException>(() => ImageBytes.ReadAsync(new NonSeekable(bytes), 4, default, 4));
        using var stream = new MemoryStream(bytes);
        Assert.Null(await ImageBytes.ReadAsync(stream, 2, default));
        Assert.Equal(0, stream.Position);
        stream.Position = 1;
        Assert.Equal(bytes[1..], await ImageBytes.ReadAsync(stream, 2, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ImageBytes.ReadAsync(stream, 3, new(true)));
    }

    [Fact]
    public async Task VariantsAreStoredBesideTheParentAndRemovedWhenTheParentDisappears()
    {
        var root = Path.Combine(Path.GetTempPath(), "emenda-variants-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oss = new LocalFileOssService(root);
            using var image = RasterFixture.Create(900, 600);
            var bytes = image.ToByteArray(MagickFormat.Png);
            var parent = await oss.UploadAsync(bytes, "page.png", "image/png", OssBucket.Mistakes, "legacy/2026");
            (bool stored, Dictionary<string, byte[]> variants) = await ImageVariants.StoreAsync(oss, parent, bytes);
            Assert.True(stored);
            Assert.True(await ImageVariants.AllExistAsync(oss, parent));
            Assert.Equal(variants["small"], await ImageVariants.TryReadAsync(oss, parent, "small"));
            Assert.Equal("mistakes/legacy/2026/page_small.jpg", ImageVariants.PathFor(parent, "small"));

            // A deleter removed the parent before this writer finished: the writer cleans up after itself.
            var gone = "mistakes/legacy/2026/deleted.png";
            var kept = (await ImageVariants.StoreAsync(oss, gone, bytes)).Stored;
            Assert.False(kept);
            foreach (var (size, _) in ImageVariants.Sizes) Assert.False(await oss.ObjectExistsAsync(ImageVariants.PathFor(gone, size)));

            // A read renders on a cache miss and never needs the parent again afterwards.
            await ImageVariants.DiscardAsync(oss, parent);
            var calls = 0;
            var ready = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var requests = Enumerable.Range(0, 16).Select(index => ImageVariants.ReadOrCreateAsync(
                oss, parent, index % 2 == 0 ? "thumbnail" : "small",
                _ => { Interlocked.Increment(ref calls); return ready.Task; })).ToArray();
            using var cancellation = new CancellationTokenSource();
            var waiter = ImageVariants.ReadOrCreateAsync(oss, parent, "medium", _ => ready.Task, cancellation.Token);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
            ready.SetResult(bytes);
            var results = await Task.WhenAll(requests);
            for (var index = 0; index < results.Length; index++)
                Assert.Equal(variants[index % 2 == 0 ? "thumbnail" : "small"], results[index]);
            var thumbnail = results[0];
            Assert.Equal(1, calls);
            Assert.Equal(thumbnail, await ImageVariants.ReadOrCreateAsync(oss, parent, "thumbnail", _ => { calls++; return Task.FromResult(bytes); }));
            Assert.Equal(1, calls);
            await Assert.ThrowsAsync<ArgumentException>(() => ImageVariants.ReadOrCreateAsync(oss, parent, "large", _ => Task.FromResult(bytes)));
            await Assert.ThrowsAsync<ArgumentException>(() => ThumbnailHelper.GetOrGenerateThumbnailAsync(parent, "huge", oss));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ManagedLegacyVariantCapsOriginalReadBudget()
    {
        var row = new ManagedLegacyImageStore.Entry
        {
            Path = $"emenda-image:{Guid.NewGuid():N}",
            MediaType = "image/png",
            Sha256 = new string('0', 64)
        };
        var storage = new Mock<IOssService>(MockBehavior.Strict);
        storage.Setup(s => s.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, CancellationToken _) => path == row.ObjectKey ? (Stream?)new EndlessStream() : null);
        await Assert.ThrowsAsync<IOException>(() =>
            ManagedLegacyImageStore.ReadVariantAsync(storage.Object, row, "thumbnail", default));
    }

    private sealed class EndlessStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)7, offset, count);
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task ResolvedStoreReadsCachedVariantByResolvedKeyOnce()
    {
        using var image = RasterFixture.Create(300, 200);
        var variants = ImageVariants.Render(image.ToByteArray(MagickFormat.Png));
        var store = new ResolvingStore("emenda/mistake-images/s/photo/original.png");
        store.Objects[ImageVariants.PathFor(store.ReadKey, "thumbnail")] = variants["thumbnail"];
        var bytes = await ImageVariants.ReadOrCreateAsync(store, "mistakes/legacy/photo.png", "thumbnail",
            _ => throw new InvalidOperationException("A cache hit must not load the parent."));
        Assert.Equal(variants["thumbnail"], bytes);
        Assert.Equal(1, store.ResolveReadCalls);
        Assert.Equal(0, store.ResolveWriteCalls);
        Assert.Equal(0, store.ObjectExistsCalls);
        Assert.Equal(0, store.DownloadCalls);
        Assert.Equal(1, store.OpenResolvedCalls);
    }

    [Fact]
    public async Task ResolvedStoreChecksEveryVariantByResolvedKey()
    {
        using var image = RasterFixture.Create(160, 120);
        var variants = ImageVariants.Render(image.ToByteArray(MagickFormat.Png));
        var store = new ResolvingStore("emenda/mistake-images/s/photo/original.png");
        foreach (var (size, _) in ImageVariants.Sizes)
            store.Objects[ImageVariants.PathFor(store.ReadKey, size)] = variants[size];
        Assert.True(await ImageVariants.AllExistAsync(store, "mistakes/legacy/photo.png"));
        Assert.Equal(1, store.ResolveReadCalls);
        Assert.Equal(3, store.ObjectExistsResolvedCalls);
        Assert.Equal(0, store.ObjectExistsCalls);
        Assert.Equal(0, store.DownloadCalls);
    }

    [Fact]
    public async Task MissingVariantRendersOnceAndStoresAtResolvedWriteKey()
    {
        using var image = RasterFixture.Create(900, 600);
        var bytes = image.ToByteArray(MagickFormat.Png);
        var expected = ImageVariants.Render(bytes);
        var store = new ResolvingStore("emenda/mistake-images/s/photo/original.png");
        store.Objects[store.ReadKey] = bytes;
        var calls = 0;
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            ImageVariants.ReadOrCreateAsync(store, "mistakes/legacy/photo.png",
                index % 2 == 0 ? "thumbnail" : "small",
                _ => { Interlocked.Increment(ref calls); return Task.FromResult(bytes); })));
        Assert.Equal(1, calls);
        Assert.Equal(expected["thumbnail"], results[0]);
        Assert.Equal(expected["small"], results[1]);
        Assert.Equal(3, store.UploadResolvedCalls);
        foreach (var (size, _) in ImageVariants.Sizes)
            Assert.Equal(expected[size], store.Objects[ImageVariants.PathFor(store.WriteKey, size)]);
        Assert.Equal(0, store.ObjectExistsCalls);
        Assert.Equal(0, store.DownloadCalls);
        Assert.Equal(8, store.ResolveReadCalls);
        Assert.Equal(1, store.ResolveWriteCalls);
    }

    [Fact]
    public async Task DifferentParentsRenderWithoutWaitingForEachOther()
    {
        var root = Path.Combine(Path.GetTempPath(), "emenda-flight-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalFileOssService(root);
            using var image = RasterFixture.Create(320, 200);
            var bytes = image.ToByteArray(MagickFormat.Png);
            var expected = ImageVariants.Render(bytes);
            var release = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slow = ImageVariants.ReadOrCreateAsync(store, "mistakes/legacy/slow.png", "thumbnail", _ =>
            {
                entered.TrySetResult(true);
                return release.Task;
            });
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var fast = await ImageVariants.ReadOrCreateAsync(store, "mistakes/legacy/fast.png", "small",
                _ => Task.FromResult(bytes)).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expected["small"], fast);
            release.SetResult(bytes);
            Assert.Equal(expected["thumbnail"], await slow.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ConcurrentFlightsAreBoundedAcrossDistinctParents()
    {
        using var image = RasterFixture.Create(200, 120);
        var bytes = image.ToByteArray(MagickFormat.Png);
        var expected = ImageVariants.Render(bytes);
        var store = new ResolvingStore("", identity: true);
        var limit = ImageVariants.MaxConcurrentFlights;
        var total = limit * 4;
        for (var index = 0; index < total; index++)
            store.Objects[$"mistakes/legacy/parent-{index}.png"] = bytes;
        var entered = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, total)
            .Select(index => ImageVariants.ReadOrCreateAsync(store, $"mistakes/legacy/parent-{index}.png", "thumbnail",
                async _ =>
                {
                    Interlocked.Increment(ref entered);
                    await release.Task;
                    return bytes;
                }))
            .ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (Volatile.Read(ref entered) < limit) await Task.Delay(10, timeout.Token);
        await Task.Delay(50);
        Assert.Equal(limit, Volatile.Read(ref entered));
        release.SetResult();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.All(results, result => Assert.Equal(expected["thumbnail"], result));
        Assert.Equal(total, Volatile.Read(ref entered));
    }

    [Fact]
    public async Task SharedOriginalVariantsRenderOncePerParent()
    {
        using var image = RasterFixture.Create(500, 300);
        var bytes = image.ToByteArray(MagickFormat.Png);
        var expected = ImageVariants.Render(bytes);
        var store = new ResolvingStore("unused");
        var calls = 0;
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string path = "student-originals/job/student/originals/image";
        var tasks = Enumerable.Range(0, 8).Select(_ => ImageVariants.RenderOnceAsync(store, path, _ =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult(true);
            return ready.Task;
        })).ToArray();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ready.SetResult(bytes);
        var rendered = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, calls);
        Assert.All(rendered, item => Assert.Equal(expected["small"], item["small"]));
    }

    [Fact]
    public async Task ThumbnailHelperGeneratesOnceForConcurrentMisses()
    {
        var root = Path.Combine(Path.GetTempPath(), "emenda-thumb-flight-" + Guid.NewGuid().ToString("N"));
        try
        {
            var inner = new LocalFileOssService(root);
            using var image = RasterFixture.Create(640, 480);
            var bytes = image.ToByteArray(MagickFormat.Png);
            var parent = await inner.UploadAsync(bytes, "page.png", "image/png", OssBucket.Mistakes, "legacy/thumbs");
            var thumbnailPath = ThumbnailHelper.GetThumbnailPath(parent, "thumbnail");
            const int requests = 8;
            var oss = new CountingOssService(inner, parent, thumbnailPath, requests);
            var tasks = Enumerable.Range(0, requests)
                .Select(_ => ThumbnailHelper.GetOrGenerateThumbnailAsync(parent, "thumbnail", oss))
                .ToArray();
            await oss.AllChecked.WaitAsync(TimeSpan.FromSeconds(5));
            oss.ReleaseParent();
            var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));
            var expectedUrl = await inner.GetPresignedUrlAsync(thumbnailPath);
            Assert.All(results, result => Assert.Equal(3600, result.expirySeconds));
            Assert.All(results, result => Assert.Equal(expectedUrl, result.url));
            Assert.Equal(1, oss.ParentReads);
            Assert.True(await inner.ObjectExistsAsync(thumbnailPath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task ThumbnailHelperHonorsCallerCancellation()
    {
        var root = Path.Combine(Path.GetTempPath(), "emenda-thumb-cancel-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new LocalFileOssService(root);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ThumbnailHelper.GetOrGenerateThumbnailAsync("mistakes/legacy/page.png", "thumbnail", store, ct: cancellation.Token));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    private sealed class ResolvingStore(string readKey, bool identity = false) : IOssService, IOssPathResolver
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public string ReadKey { get; } = readKey;
        public string WriteKey { get; set; } = readKey;
        public int ResolveReadCalls;
        public int ResolveWriteCalls;
        public int OpenResolvedCalls;
        public int ObjectExistsResolvedCalls;
        public int UploadResolvedCalls;
        public int ObjectExistsCalls;
        public int DownloadCalls;

        public Task<string> ResolveReadKeyAsync(string handle, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ResolveReadCalls);
            return Task.FromResult(identity ? handle : ReadKey);
        }

        public Task<string> ResolveWriteKeyAsync(string handle, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ResolveWriteCalls);
            return Task.FromResult(identity ? handle : WriteKey);
        }

        public Task<Stream?> OpenReadResolvedAsync(string key, CancellationToken ct = default)
        {
            Interlocked.Increment(ref OpenResolvedCalls);
            return Task.FromResult(Objects.TryGetValue(key, out var bytes) ? (Stream?)new MemoryStream(bytes) : null);
        }

        public Task<bool> ObjectExistsResolvedAsync(string key, CancellationToken ct = default)
        {
            Interlocked.Increment(ref ObjectExistsResolvedCalls);
            return Task.FromResult(Objects.ContainsKey(key));
        }

        public Task<string> GetPresignedUrlResolvedAsync(string key, int expirySeconds = 3600) =>
            Task.FromResult($"https://oss.example/{key}");

        public Task<string> UploadResolvedAsync(byte[] data, string key, string contentType, CancellationToken ct = default)
        {
            Interlocked.Increment(ref UploadResolvedCalls);
            Objects[key] = data;
            return Task.FromResult(key);
        }

        public Task<Stream?> OpenReadAsync(string objectPath, CancellationToken ct = default) =>
            OpenReadResolvedAsync(objectPath, ct);

        public Task<Stream> DownloadAsync(string objectPath)
        {
            Interlocked.Increment(ref DownloadCalls);
            return Task.FromResult<Stream>(new MemoryStream(Objects[objectPath]));
        }

        public Task<bool> ObjectExistsAsync(string objectPath)
        {
            Interlocked.Increment(ref ObjectExistsCalls);
            return Task.FromResult(Objects.ContainsKey(objectPath));
        }

        public Task<string> UploadAsync(byte[] data, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null) =>
            Task.FromResult($"{bucket}/{folder}/{fileName}");

        public Task<bool> DeleteAsync(string objectPath) => Task.FromResult(Objects.Remove(objectPath));

        public Task<string> GetPresignedUrlAsync(string objectPath, int expirySeconds = 3600) =>
            Task.FromResult($"https://oss.example/{objectPath}");

        public Task<bool> CheckConnectivityAsync() => Task.FromResult(true);

        public Task<List<OssObjectInfo>> ListExtractionObjectsAsync(Guid jobId) => Task.FromResult(new List<OssObjectInfo>());
    }

    private sealed class CountingOssService(IOssService inner, string parentPath, string thumbnailPath, int expectedChecks) : IOssService
    {
        private int _checks;
        private int _parentReads;
        private readonly TaskCompletionSource<bool> _allChecked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseParent = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task AllChecked => _allChecked.Task;
        public int ParentReads => Volatile.Read(ref _parentReads);

        public void ReleaseParent() => _releaseParent.TrySetResult(true);

        public Task<string> UploadAsync(byte[] data, string fileName, string contentType, OssBucket bucket = OssBucket.Uploads, string? folder = null) =>
            inner.UploadAsync(data, fileName, contentType, bucket, folder);

        public Task<Stream> DownloadAsync(string objectPath) => inner.DownloadAsync(objectPath);

        public Task<Stream?> OpenReadAsync(string objectPath, CancellationToken ct = default)
        {
            if (objectPath != parentPath) return inner.OpenReadAsync(objectPath, ct);
            Interlocked.Increment(ref _parentReads);
            return ReadParentAsync(ct);
        }

        private async Task<Stream?> ReadParentAsync(CancellationToken ct)
        {
            await _releaseParent.Task.WaitAsync(ct);
            return await inner.OpenReadAsync(parentPath, ct);
        }

        public Task<bool> ObjectExistsAsync(string objectPath)
        {
            if (objectPath == thumbnailPath && Interlocked.Increment(ref _checks) == expectedChecks)
                _allChecked.TrySetResult(true);
            return inner.ObjectExistsAsync(objectPath);
        }

        public Task<string> GetPresignedUrlAsync(string objectPath, int expirySeconds = 3600) =>
            inner.GetPresignedUrlAsync(objectPath, expirySeconds);

        public Task<bool> DeleteAsync(string objectPath) => inner.DeleteAsync(objectPath);

        public Task<bool> CheckConnectivityAsync() => inner.CheckConnectivityAsync();

        public Task<List<OssObjectInfo>> ListExtractionObjectsAsync(Guid jobId) =>
            inner.ListExtractionObjectsAsync(jobId);
    }
}
