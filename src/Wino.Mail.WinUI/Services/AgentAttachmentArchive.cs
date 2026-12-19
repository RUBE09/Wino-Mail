using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MimeKit;

namespace Wino.Mail.WinUI.Services;

internal sealed record ArchivePendingAttachment(
    string RelativePath,
    string FileName,
    string Sha256,
    long Size);

internal sealed record ArchivePlan(int Scanned, int Skipped, int Count)
{
    internal ImmutableArray<ArchivePendingAttachment> Pending { get; init; } = ImmutableArray<ArchivePendingAttachment>.Empty;
}

internal sealed record ArchiveResult(int Exported, int Duplicates, int Skipped);

internal sealed partial class AgentAttachmentArchive(string sourceRoot)
{
    private const string MailFileName = "mail.eml";
    private const long MaxMailBytes = 64L * 1024 * 1024;
    private const long MaxAttachmentBytes = 32L * 1024 * 1024;
    private const int MaxDestinationScanFiles = 100_000;
    private const int MaxNameStemLength = 80;
    private const int CopyBufferSize = 1024 * 1024;
    private const int FileStreamBufferSize = 64 * 1024;
    private const int MaxNameAttempts = 1000;

    private readonly string _sourceRoot = NormalizeDirectoryPath(sourceRoot);

    public Task<ArchivePlan> PreviewAsync(string keyword, CancellationToken token)
        => Task.Run(() => PreviewCoreAsync(keyword, token), token);

    public Task<ArchiveResult> ExportAsync(ArchivePlan plan, string destination, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return Task.Run(() => ExportCoreAsync(plan, destination, token), token);
    }

    private async Task<ArchivePlan> PreviewCoreAsync(string keyword, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var keywordFilter = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();

        if (!TryGetAttributes(_sourceRoot, out var rootAttributes) ||
            IsReparsePoint(rootAttributes) ||
            !IsDirectory(rootAttributes) ||
            HasReparsePointInExistingChain(_sourceRoot))
        {
            return EmptyPlan();
        }

        var pendingBuilder = ImmutableArray.CreateBuilder<ArchivePendingAttachment>();
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        var skipped = 0;

        var accountEntries = GetSortedEntries(_sourceRoot);
        if (accountEntries is null)
            return new ArchivePlan(0, 1, 0) { Pending = ImmutableArray<ArchivePendingAttachment>.Empty };

        foreach (var accountPath in accountEntries)
        {
            token.ThrowIfCancellationRequested();

            if (!TryGetAttributes(accountPath, out var accountAttributes))
            {
                skipped++;
                continue;
            }

            if (IsReparsePoint(accountAttributes))
            {
                skipped++;
                continue;
            }

            var accountName = Path.GetFileName(accountPath);
            if (!IsDirectory(accountAttributes) || !IsGuidName(accountName))
                continue;

            var messageEntries = GetSortedEntries(accountPath);
            if (messageEntries is null)
            {
                skipped++;
                continue;
            }

            foreach (var messagePath in messageEntries)
            {
                token.ThrowIfCancellationRequested();

                if (!TryGetAttributes(messagePath, out var messageAttributes))
                {
                    skipped++;
                    continue;
                }

                if (IsReparsePoint(messageAttributes))
                {
                    skipped++;
                    continue;
                }

                var messageName = Path.GetFileName(messagePath);
                if (!IsDirectory(messageAttributes) || !IsGuidName(messageName))
                    continue;

                scanned++;
                skipped += await ScanMessageAsync(
                    messagePath,
                    accountName,
                    messageName,
                    keywordFilter,
                    pendingBuilder,
                    seenHashes,
                    token).ConfigureAwait(false);
            }
        }

        return new ArchivePlan(scanned, skipped, pendingBuilder.Count)
        {
            Pending = pendingBuilder.ToImmutable()
        };
    }

    private async Task<int> ScanMessageAsync(
        string messageDirectory,
        string accountName,
        string messageName,
        string? keywordFilter,
        ImmutableArray<ArchivePendingAttachment>.Builder pendingBuilder,
        HashSet<string> seenHashes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var entries = GetSortedEntries(messageDirectory);
        if (entries is null)
            return 1;

        string? mailPath = null;
        string? mailEntryName = null;

        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, MailFileName, StringComparison.OrdinalIgnoreCase))
            {
                mailPath = entry;
                mailEntryName = name;
                break;
            }
        }

        if (mailPath is null || mailEntryName is null)
            return 1;

        if (!TryOpenRegularFile(mailPath, MaxMailBytes, out var stream, out var length) || stream is null)
            return 1;

        using (stream)
        {
            if (length == 0)
                return 1;

            if (!HasHeaderBodySeparator(stream, token))
                return 1;

            MimeMessage message;
            try
            {
                message = await MimeMessage.LoadAsync(stream, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                return 1;
            }

            if (message.Headers.Count == 0)
                return 1;

            string subject;
            try
            {
                subject = message.Subject ?? string.Empty;
            }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                return 1;
            }

            if (keywordFilter is not null &&
                !subject.Contains(keywordFilter, StringComparison.OrdinalIgnoreCase))
            {
                return 0;
            }

            var relativePath = string.Concat(accountName, "/", messageName, "/", mailEntryName);
            var skipped = 0;

            foreach (var part in EnumerateLeafParts(message))
            {
                token.ThrowIfCancellationRequested();

                string? rawName;
                try
                {
                    rawName = part.FileName;
                }
                catch (Exception)
                {
                    skipped++;
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rawName) ||
                    !TrySplitDocumentName(rawName, out var stem, out var extension))
                {
                    continue;
                }

                if (!TryComputePartHash(part, token, out var hash, out var size))
                {
                    skipped++;
                    continue;
                }

                if (!seenHashes.Add(hash))
                {
                    skipped++;
                    continue;
                }

                var safeStem = SanitizeStem(stem);
                pendingBuilder.Add(new ArchivePendingAttachment(
                    relativePath,
                    safeStem + extension,
                    hash,
                    size));
            }

            return skipped;
        }
    }

    private async Task<ArchiveResult> ExportCoreAsync(ArchivePlan plan, string destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var destinationRoot = PrepareDestination(destination);
        var seenHashes = ScanExistingDestination(destinationRoot, token);
        var pending = plan.Pending.IsDefault
            ? ImmutableArray<ArchivePendingAttachment>.Empty
            : plan.Pending;

        var exported = 0;
        var duplicates = 0;
        var skipped = 0;

        foreach (var item in pending)
        {
            token.ThrowIfCancellationRequested();

            if (item is null)
            {
                skipped++;
                continue;
            }

            var outcome = await ExportEntryAsync(item, destinationRoot, seenHashes, token).ConfigureAwait(false);
            switch (outcome)
            {
                case ExportEntryOutcome.Exported:
                    exported++;
                    break;
                case ExportEntryOutcome.Duplicate:
                    duplicates++;
                    break;
                default:
                    skipped++;
                    break;
            }
        }

        token.ThrowIfCancellationRequested();
        return new ArchiveResult(exported, duplicates, skipped);
    }

    private async Task<ExportEntryOutcome> ExportEntryAsync(
        ArchivePendingAttachment entry,
        string destinationRoot,
        HashSet<string> seenHashes,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (!IsValidSha256(entry.Sha256) ||
            entry.Size <= 0 ||
            entry.Size > MaxAttachmentBytes ||
            !TryGetOutputName(entry.FileName, out var stem, out var extension) ||
            !TryResolveSourceMailPath(entry.RelativePath, out var mailPath))
        {
            return ExportEntryOutcome.Skipped;
        }

        var expectedHash = entry.Sha256.ToLowerInvariant();

        if (!TryOpenRegularFile(mailPath, MaxMailBytes, out var stream, out var length) || stream is null)
            return ExportEntryOutcome.Skipped;

        using (stream)
        {
            if (length == 0 || !HasHeaderBodySeparator(stream, token))
                return ExportEntryOutcome.Skipped;

            MimeMessage message;
            try
            {
                message = await MimeMessage.LoadAsync(stream, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                return ExportEntryOutcome.Skipped;
            }

            if (message.Headers.Count == 0)
                return ExportEntryOutcome.Skipped;

            MimePart? match = null;

            foreach (var part in EnumerateLeafParts(message))
            {
                token.ThrowIfCancellationRequested();

                string? rawName;
                try
                {
                    rawName = part.FileName;
                }
                catch (Exception)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(rawName) ||
                    !TrySplitDocumentName(rawName, out _, out _))
                {
                    continue;
                }

                if (TryComputePartHash(part, token, out var hash, out var size) &&
                    size == entry.Size &&
                    string.Equals(hash, expectedHash, StringComparison.Ordinal))
                {
                    match = part;
                    break;
                }
            }

            if (match is null)
                return ExportEntryOutcome.Skipped;

            if (seenHashes.Contains(expectedHash))
                return ExportEntryOutcome.Duplicate;

            return WriteAttachment(match, expectedHash, stem, extension, destinationRoot, seenHashes, token);
        }
    }

    private static ExportEntryOutcome WriteAttachment(
        MimePart part,
        string expectedHash,
        string stem,
        string extension,
        string destinationRoot,
        HashSet<string> seenHashes,
        CancellationToken token)
    {
        for (var index = 1; index <= MaxNameAttempts; index++)
        {
            token.ThrowIfCancellationRequested();

            var fileName = index == 1
                ? stem + extension
                : string.Concat(stem, " (", index.ToString(CultureInfo.InvariantCulture), ")", extension);
            var candidatePath = Path.Combine(destinationRoot, fileName);

            if (EntryExists(candidatePath))
                continue;

            FileStream? output;
            try
            {
                output = new FileStream(
                    candidatePath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    FileStreamBufferSize,
                    FileOptions.SequentialScan);
            }
            catch (IOException) when (EntryExists(candidatePath))
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                return ExportEntryOutcome.Skipped;
            }

            if (output is null)
                return ExportEntryOutcome.Skipped;

            var keepFile = false;

            try
            {
                using (output)
                {
                    var content = part.Content;
                    if (content is null)
                        return ExportEntryOutcome.Skipped;

                    using (var sink = new HashingStream(output, MaxAttachmentBytes, token))
                    {
                        token.ThrowIfCancellationRequested();
                        content.DecodeTo(sink);
                        token.ThrowIfCancellationRequested();

                        if (sink.BytesWritten <= 0 ||
                            !string.Equals(sink.GetSha256Hex(), expectedHash, StringComparison.Ordinal))
                        {
                            return ExportEntryOutcome.Skipped;
                        }
                    }

                    output.Flush(flushToDisk: true);
                    keepFile = true;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                token.ThrowIfCancellationRequested();
                return ExportEntryOutcome.Skipped;
            }
            finally
            {
                if (!keepFile)
                    TryDeleteFile(candidatePath);
            }

            if (!keepFile)
                return ExportEntryOutcome.Skipped;

            seenHashes.Add(expectedHash);
            return ExportEntryOutcome.Exported;
        }

        return ExportEntryOutcome.Skipped;
    }

    private string PrepareDestination(string destination)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);

        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));

        if (HasReparsePointInExistingChain(fullPath))
            throw new InvalidOperationException("The destination path contains a link or junction.");

        if (IsSameOrWithin(_sourceRoot, fullPath) || IsSameOrWithin(fullPath, _sourceRoot))
            throw new ArgumentException("The destination directory must not overlap the source directory.", nameof(destination));

        if (TryGetAttributes(fullPath, out var attributes))
        {
            if (IsReparsePoint(attributes) || !IsDirectory(attributes))
                throw new IOException("The destination path is not a regular directory.");
        }
        else
        {
            try
            {
                Directory.CreateDirectory(fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                throw new IOException("The destination directory could not be created.", ex);
            }

            if (HasReparsePointInExistingChain(fullPath) ||
                !TryGetAttributes(fullPath, out attributes) ||
                IsReparsePoint(attributes) ||
                !IsDirectory(attributes))
            {
                throw new InvalidOperationException("The destination path is not a safe directory.");
            }
        }

        return fullPath;
    }

    private static HashSet<string> ScanExistingDestination(string destinationRoot, CancellationToken token)
    {
        var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = GetSortedEntries(destinationRoot);
        if (entries is null)
            throw new IOException("The destination directory could not be read.");

        var scanned = 0;

        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();

            if (scanned >= MaxDestinationScanFiles)
                break;

            if (!TryGetAttributes(entry, out var attributes) ||
                IsReparsePoint(attributes) ||
                IsDirectory(attributes))
            {
                continue;
            }

            SplitExtension(Path.GetFileName(entry), out _, out var extension);
            if (!IsAllowedExtension(extension.ToLowerInvariant()))
                continue;

            long length;
            try
            {
                length = new FileInfo(entry).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                continue;
            }

            if (length <= 0 || length > MaxAttachmentBytes)
                continue;

            scanned++;

            if (TryHashFile(entry, MaxAttachmentBytes, token, out var hash))
                hashes.Add(hash);
        }

        return hashes;
    }

    private bool TryResolveSourceMailPath(string? relativePath, out string mailPath)
    {
        mailPath = string.Empty;

        if (string.IsNullOrWhiteSpace(relativePath))
            return false;

        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.None);
        if (segments.Length != 3 ||
            !IsGuidName(segments[0]) ||
            !IsGuidName(segments[1]) ||
            !string.Equals(segments[2], MailFileName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!TryGetAttributes(_sourceRoot, out var rootAttributes) ||
            IsReparsePoint(rootAttributes) ||
            !IsDirectory(rootAttributes) ||
            HasReparsePointInExistingChain(_sourceRoot))
        {
            return false;
        }

        var accountPath = Path.Combine(_sourceRoot, segments[0]);
        if (!TryGetAttributes(accountPath, out var accountAttributes) ||
            IsReparsePoint(accountAttributes) ||
            !IsDirectory(accountAttributes))
        {
            return false;
        }

        var messagePath = Path.Combine(accountPath, segments[1]);
        if (!TryGetAttributes(messagePath, out var messageAttributes) ||
            IsReparsePoint(messageAttributes) ||
            !IsDirectory(messageAttributes))
        {
            return false;
        }

        var candidate = Path.Combine(messagePath, segments[2]);
        var fullPath = Path.GetFullPath(candidate);
        if (!IsPathWithinRoot(fullPath))
            return false;

        mailPath = fullPath;
        return true;
    }

    private bool IsPathWithinRoot(string fullPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var prefix = _sourceRoot.EndsWith(Path.DirectorySeparatorChar)
            ? _sourceRoot
            : _sourceRoot + Path.DirectorySeparatorChar;

        return fullPath.StartsWith(prefix, comparison);
    }

    private static bool TryComputePartHash(MimePart part, CancellationToken token, out string hash, out long size)
    {
        hash = string.Empty;
        size = 0;

        try
        {
            token.ThrowIfCancellationRequested();
            var content = part.Content;
            if (content is null)
                return false;

            using var sink = new HashingStream(null, MaxAttachmentBytes, token);
            content.DecodeTo(sink);
            token.ThrowIfCancellationRequested();

            size = sink.BytesWritten;
            if (size <= 0)
                return false;

            hash = sink.GetSha256Hex();
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static bool TryOpenRegularFile(
        string path,
        long maximumBytes,
        out FileStream? stream,
        out long length)
    {
        stream = null;
        length = 0;

        if (!TryGetAttributes(path, out var attributes) ||
            IsReparsePoint(attributes) ||
            IsDirectory(attributes))
        {
            return false;
        }

        FileStream? opened = null;

        try
        {
            opened = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileStreamBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (!TryGetAttributes(path, out var afterAttributes) ||
                IsReparsePoint(afterAttributes) ||
                IsDirectory(afterAttributes))
            {
                opened.Dispose();
                return false;
            }

            length = opened.Length;
            if (length < 0 || length > maximumBytes)
            {
                opened.Dispose();
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            opened?.Dispose();
            return false;
        }

        stream = opened;
        return true;
    }

    private static bool TryHashFile(string path, long maximumBytes, CancellationToken token, out string hash)
    {
        hash = string.Empty;

        if (!TryGetAttributes(path, out var attributes) ||
            IsReparsePoint(attributes) ||
            IsDirectory(attributes))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileStreamBufferSize,
                FileOptions.SequentialScan);

            if (!TryGetAttributes(path, out var afterAttributes) ||
                IsReparsePoint(afterAttributes) ||
                IsDirectory(afterAttributes) ||
                stream.Length <= 0 ||
                stream.Length > maximumBytes)
            {
                return false;
            }

            using var incremental = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);

            try
            {
                long total = 0;

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var read = stream.Read(buffer, 0, buffer.Length);
                    if (read == 0)
                        break;

                    total += read;
                    if (total > maximumBytes)
                        return false;

                    incremental.AppendData(buffer, 0, read);
                }

                if (total <= 0)
                    return false;

                hash = Convert.ToHexString(incremental.GetHashAndReset()).ToLowerInvariant();
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static bool HasHeaderBodySeparator(FileStream stream, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(FileStreamBufferSize);

        try
        {
            stream.Position = 0;
            var breaks = 0;
            var afterCarriageReturn = false;

            while (true)
            {
                token.ThrowIfCancellationRequested();
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                    return false;

                for (var i = 0; i < read; i++)
                {
                    var value = buffer[i];

                    if (afterCarriageReturn)
                    {
                        afterCarriageReturn = false;
                        if (value == (byte)'\n')
                            continue;
                    }

                    if (value == (byte)'\r')
                    {
                        afterCarriageReturn = true;
                        breaks++;
                        if (breaks >= 2)
                            return true;
                    }
                    else if (value == (byte)'\n')
                    {
                        breaks++;
                        if (breaks >= 2)
                            return true;
                    }
                    else
                    {
                        breaks = 0;
                    }
                }
            }
        }
        finally
        {
            try
            {
                stream.Position = 0;
            }
            catch (IOException)
            {
            }

            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IEnumerable<MimePart> EnumerateLeafParts(MimeMessage message)
    {
        if (message.Body is null)
            yield break;

        var stack = new Stack<MimeEntity>();
        stack.Push(message.Body);

        while (stack.Count > 0)
        {
            var entity = stack.Pop();

            if (entity is Multipart multipart)
            {
                for (var i = multipart.Count - 1; i >= 0; i--)
                {
                    var child = multipart[i];
                    if (child is not null)
                        stack.Push(child);
                }

                continue;
            }

            if (entity is MessagePart)
                continue;

            if (entity is MimePart part)
            {
                if (string.Equals(
                    part.ContentType?.MimeType,
                    "message/rfc822",
                    StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                yield return part;
            }
        }
    }

    private static bool TryGetOutputName(string? fileName, out string stem, out string extension)
    {
        stem = string.Empty;
        extension = string.Empty;

        if (!TrySplitDocumentName(fileName, out var rawStem, out var parsedExtension))
            return false;

        stem = SanitizeStem(rawStem);
        extension = parsedExtension;
        return stem.Length > 0 && IsAllowedExtension(extension);
    }

    private static bool TrySplitDocumentName(string? rawName, out string stem, out string extension)
    {
        stem = string.Empty;
        extension = string.Empty;

        if (string.IsNullOrWhiteSpace(rawName))
            return false;

        var name = rawName.Replace('\\', '/');
        var slashIndex = name.LastIndexOf('/');
        if (slashIndex >= 0)
            name = name[(slashIndex + 1)..];

        name = name.Trim().TrimEnd(' ', '.');
        if (name.Length == 0)
            return false;

        SplitExtension(name, out var rawStem, out var rawExtension);
        var lowerExtension = rawExtension.ToLowerInvariant();

        if (!IsAllowedExtension(lowerExtension))
            return false;

        stem = rawStem;
        extension = lowerExtension;
        return true;
    }

    private static void SplitExtension(string name, out string stem, out string extension)
    {
        var lastDot = name.LastIndexOf('.');
        if (lastDot < 0)
        {
            stem = name;
            extension = string.Empty;
            return;
        }

        var allDots = true;
        for (var i = 0; i < lastDot; i++)
        {
            if (name[i] != '.')
            {
                allDots = false;
                break;
            }
        }

        if (allDots)
        {
            stem = name;
            extension = string.Empty;
            return;
        }

        stem = name[..lastDot];
        extension = name[lastDot..];
    }

    private static bool IsAllowedExtension(string extension)
        => extension is ".pdf" or ".docx" or ".xlsx" or ".csv";

    private static string SanitizeStem(string stem)
    {
        var builder = new StringBuilder(stem.Length);

        for (var i = 0; i < stem.Length; i++)
        {
            var character = stem[i];

            if (char.IsHighSurrogate(character) &&
                i + 1 < stem.Length &&
                char.IsLowSurrogate(stem[i + 1]))
            {
                builder.Append(character);
                builder.Append(stem[i + 1]);
                i++;
                continue;
            }

            if (IsInvalidFileNameCharacter(character) || !IsPrintableCharacter(character))
                builder.Append('_');
            else
                builder.Append(character);
        }

        var cleaned = builder.ToString().Trim(' ', '.');
        cleaned = TruncateStem(cleaned).Trim(' ', '.');

        if (cleaned.Length == 0)
            return "attachment";

        var dotIndex = cleaned.IndexOf('.');
        var reservedCandidate = (dotIndex >= 0 ? cleaned[..dotIndex] : cleaned).ToUpperInvariant();

        if (IsReservedName(reservedCandidate))
        {
            cleaned = TruncateStem("_" + cleaned).Trim(' ', '.');
            if (cleaned.Length == 0)
                return "attachment";
        }

        return cleaned;
    }

    private static bool IsInvalidFileNameCharacter(char character)
        => character < 0x20 ||
           character == 0x7F ||
           character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*';

    private static bool IsPrintableCharacter(char character)
    {
        if (character == ' ')
            return true;

        return char.GetUnicodeCategory(character) is not (
            UnicodeCategory.Control or
            UnicodeCategory.Format or
            UnicodeCategory.Surrogate or
            UnicodeCategory.PrivateUse or
            UnicodeCategory.OtherNotAssigned or
            UnicodeCategory.LineSeparator or
            UnicodeCategory.ParagraphSeparator or
            UnicodeCategory.SpaceSeparator);
    }

    private static string TruncateStem(string value)
    {
        if (value.Length <= MaxNameStemLength)
            return value;

        var index = 0;
        var count = 0;

        while (index < value.Length && count < MaxNameStemLength)
        {
            var step = char.IsHighSurrogate(value[index]) &&
                       index + 1 < value.Length &&
                       char.IsLowSurrogate(value[index + 1])
                ? 2
                : 1;
            index += step;
            count++;
        }

        return value[..index];
    }

    private static bool IsReservedName(string name)
    {
        if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            return true;

        if (name.Length != 4 ||
            (!name.StartsWith("COM", StringComparison.Ordinal) &&
             !name.StartsWith("LPT", StringComparison.Ordinal)))
        {
            return false;
        }

        var suffix = name[3];
        return (suffix is >= '1' and <= '9') || suffix is '¹' or '²' or '³';
    }

    private static bool IsValidSha256(string? hash)
    {
        if (hash is null || hash.Length != 64)
            return false;

        foreach (var character in hash)
        {
            if (!char.IsAsciiHexDigit(character))
                return false;
        }

        return true;
    }

    private static bool IsGuidName(string? name)
        => !string.IsNullOrEmpty(name) && Guid.TryParseExact(name, "D", out _);

    private static bool IsSameOrWithin(string parent, string child)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var parentPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
        var childPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));

        if (string.Equals(parentPath, childPath, comparison))
            return true;

        var prefix = parentPath.EndsWith(Path.DirectorySeparatorChar)
            ? parentPath
            : parentPath + Path.DirectorySeparatorChar;

        return childPath.StartsWith(prefix, comparison);
    }

    private static bool HasReparsePointInExistingChain(string path)
    {
        var components = new Stack<string>();
        var current = Path.GetFullPath(path);

        while (true)
        {
            components.Push(current);
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal))
                break;
            current = parent;
        }

        while (components.Count > 0)
        {
            var item = components.Pop();
            if (TryGetAttributes(item, out var attributes) && IsReparsePoint(attributes))
                return true;
        }

        return false;
    }

    private static bool EntryExists(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return true;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
        }
    }

    private static List<string>? GetSortedEntries(string directory)
    {
        try
        {
            var entries = new List<string>();

            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                entries.Add(entry);

            entries.Sort(static (left, right) =>
            {
                var comparison = StringComparer.OrdinalIgnoreCase.Compare(
                    Path.GetFileName(left),
                    Path.GetFileName(right));
                return comparison != 0
                    ? comparison
                    : StringComparer.Ordinal.Compare(left, right);
            });

            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static bool TryGetAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            attributes = default;
            return false;
        }
    }

    private static bool IsReparsePoint(FileAttributes attributes)
        => (attributes & FileAttributes.ReparsePoint) != 0;

    private static bool IsDirectory(FileAttributes attributes)
        => (attributes & FileAttributes.Directory) != 0;

    private static string NormalizeDirectoryPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static ArchivePlan EmptyPlan()
        => new(0, 0, 0) { Pending = ImmutableArray<ArchivePendingAttachment>.Empty };

    private enum ExportEntryOutcome
    {
        Exported,
        Duplicate,
        Skipped
    }

    private sealed class AttachmentTooLargeException : Exception
    {
    }

    private sealed partial class HashingStream : Stream
    {
        private readonly Stream? _target;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly long _maximumBytes;
        private readonly CancellationToken _token;
        private long _bytesWritten;
        private bool _disposed;

        public HashingStream(Stream? target, long maximumBytes, CancellationToken token)
        {
            _target = target;
            _maximumBytes = maximumBytes;
            _token = token;
        }

        public long BytesWritten => _bytesWritten;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _bytesWritten;

        public override long Position
        {
            get => _bytesWritten;
            set => throw new NotSupportedException();
        }

        public string GetSha256Hex()
            => Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();

        public override void Flush() => _target?.Flush();

        public override int Read(byte[] buffer, int offset, int count)
            => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin)
            => throw new NotSupportedException();

        public override void SetLength(long value)
            => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
            => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _token.ThrowIfCancellationRequested();

            if (buffer.Length == 0)
                return;

            if (_bytesWritten > _maximumBytes - buffer.Length)
                throw new AttachmentTooLargeException();

            _hash.AppendData(buffer);
            _target?.Write(buffer);
            _bytesWritten += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            Span<byte> single = stackalloc byte[1];
            single[0] = value;
            Write(single);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}