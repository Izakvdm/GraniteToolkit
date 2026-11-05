using System.Security.Cryptography;
using Granite.Toolkit.Core.Security;

namespace Granite.Toolkit.Core.Prerequisites;

/// <summary>
/// Fetches the ASP.NET Core Hosting Bundle from Microsoft when a Granite
/// release doesn't ship it (some V7.0 packages leave it out of
/// GraniteScaffold), and proves it's Microsoft's before keeping it.
/// </summary>
/// <remarks>
/// <para>
/// The installer is written to <c>&lt;name&gt;.partial</c> in the target
/// folder, hashed as it arrives, and only renamed to its real name once
/// the SHA-512 matches Microsoft's published one and Windows verifies an
/// Authenticode signature from Microsoft Corporation. On any failure the
/// partial file is deleted, so nothing unverified is ever left where the
/// wizard looks for installers.
/// </para>
/// <para>
/// The caller must pass an administrators-only folder (the Install
/// Wizard's ProgramData cache): an installer someone else could swap
/// between this check and the install would undo the check.
/// </para>
/// </remarks>
public static class HostingBundleDownloader
{
    /// <summary>Asks Microsoft which Hosting Bundle is current for a .NET major version.</summary>
    public static async Task<HostingBundleRelease> GetLatestAsync(HttpClient http, int major, CancellationToken token)
    {
        Uri url = DotNetReleaseMetadata.MetadataUrl(major);
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Microsoft's release information ({url.Host}) answered HTTP {(int)response.StatusCode}.");
        if (response.Content.Headers.ContentLength > DotNetReleaseMetadata.MaxMetadataBytes)
            throw new InvalidDataException("Microsoft's release information is unexpectedly large; not read.");

        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(new LimitedStream(stream, DotNetReleaseMetadata.MaxMetadataBytes));
        string json = await reader.ReadToEndAsync(token);
        return DotNetReleaseMetadata.LatestHostingBundle(json, major);
    }

    /// <summary>
    /// Downloads <paramref name="release"/> into <paramref name="folder"/>
    /// and returns the verified installer's path.
    /// </summary>
    /// <param name="progress">Percent complete, 0..100 (download only).</param>
    public static async Task<string> DownloadAsync(HttpClient http, HostingBundleRelease release, string folder, IProgress<int>? progress, CancellationToken token)
    {
        if (!DotNetReleaseMetadata.IsTrustedDownload(release.Url))
            throw new InvalidDataException($"Refusing to download from {release.Url}: not an HTTPS Microsoft download host.");
        if (release.FileName != Path.GetFileName(release.FileName))
            throw new InvalidDataException($"Unexpected installer name \"{release.FileName}\".");

        Directory.CreateDirectory(folder);
        string final = Path.Combine(folder, release.FileName);
        string partial = final + ".partial";
        if (File.Exists(partial)) File.Delete(partial);

        try
        {
            using (var response = await http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, token))
            {
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"{release.Url.Host} answered HTTP {(int)response.StatusCode} for {release.FileName}.");
                long? length = response.Content.Headers.ContentLength;
                if (length > DotNetReleaseMetadata.MaxInstallerBytes)
                    throw new InvalidDataException($"{release.FileName} is unexpectedly large ({length / (1024 * 1024)} MB); not downloaded.");

                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
                await using (var source = await response.Content.ReadAsStreamAsync(token))
                await using (var target = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int lastPercent = -1;
                    int read;
                    while ((read = await source.ReadAsync(buffer, token)) > 0)
                    {
                        total += read;
                        if (total > DotNetReleaseMetadata.MaxInstallerBytes)
                            throw new InvalidDataException($"{release.FileName} kept growing past {DotNetReleaseMetadata.MaxInstallerBytes / (1024 * 1024)} MB; stopped.");
                        sha.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), token);
                        if (length > 0)
                        {
                            int percent = (int)(total * 100 / length.Value);
                            if (percent != lastPercent) { progress?.Report(Math.Min(percent, 100)); lastPercent = percent; }
                        }
                    }
                }

                if (!DotNetReleaseMetadata.HashMatches(sha.GetHashAndReset(), release.Sha512))
                    throw new InvalidDataException($"{release.FileName} doesn't match the SHA-512 Microsoft publishes for it. It was deleted.");
            }

            var signature = VerifyMicrosoftSignature(partial);
            if (!signature.Ok)
                throw new InvalidDataException($"{release.FileName}: {signature.Detail} It was deleted.");

            File.Move(partial, final, overwrite: true);
            progress?.Report(100);
            return final;
        }
        catch
        {
            try { if (File.Exists(partial)) File.Delete(partial); } catch { /* best effort; a .partial is never picked up */ }
            throw;
        }
    }

    /// <summary>
    /// Windows' own Authenticode check, plus the signer must be Microsoft
    /// Corporation. Used on every prerequisite installer before it runs,
    /// whether it came with the release or was downloaded.
    /// </summary>
    public static (bool Ok, string Detail) VerifyMicrosoftSignature(string path)
    {
        var info = Authenticode.Verify(path);
        if (info.State == SignatureState.Unsigned)
            return (false, "it isn't signed, so it can't be shown to be Microsoft's.");
        if (info.State != SignatureState.Valid)
            return (false, $"its signature doesn't verify ({info.Detail}).");
        if (!DotNetReleaseMetadata.IsMicrosoftSigner(info.SignerSubject))
            return (false, $"it's signed by \"{info.SignerSubject}\", not Microsoft Corporation.");
        return (true, $"signed by Microsoft Corporation ({info.Detail})");
    }

    /// <summary>A read-only view of a stream that throws past a byte limit.</summary>
    private sealed class LimitedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _limit;
        private long _read;

        public LimitedStream(Stream inner, long limit) { _inner = inner; _limit = limit; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Count(_inner.Read(buffer, offset, count));

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Count(await _inner.ReadAsync(buffer, cancellationToken));

        private int Count(int n)
        {
            _read += n;
            if (_read > _limit) throw new InvalidDataException("Response larger than expected; stopped reading.");
            return n;
        }
    }
}
