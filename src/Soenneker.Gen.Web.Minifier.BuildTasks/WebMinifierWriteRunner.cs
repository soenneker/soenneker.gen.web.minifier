using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Css.Minify.Abstract;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Gen.Web.Minifier.BuildTasks.Abstract;
using Soenneker.Gen.Web.Minifier.BuildTasks.Dtos;
using Soenneker.JavaScript.Minifier.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Json;
using Soenneker.Utils.Runtime;

namespace Soenneker.Gen.Web.Minifier.BuildTasks;

public sealed class WebMinifierWriteRunner(
    ICssMinifier cssMinifier,
    IJavaScriptMinifier javaScriptMinifier,
    IFileUtil fileUtil,
    IDirectoryUtil directoryUtil) : IWebMinifierWriteRunner
{
    private const int HashLength = SHA256.HashSizeInBytes * 2;

    private static readonly StringComparer _pathComparer =
        RuntimeUtil.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || args[i] is not ("--projectDir" or "--options" or "--outputs") ||
                    !arguments.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException($"Invalid or duplicate argument: {args[i]}");
            }

            if (!arguments.TryGetValue("--projectDir", out string? projectDir) || string.IsNullOrWhiteSpace(projectDir))
                throw new ArgumentException("Missing required --projectDir.");
            projectDir = Path.GetFullPath(projectDir);
            if (!await directoryUtil.Exists(projectDir, cancellationToken).NoSync())
                throw new DirectoryNotFoundException($"Project directory not found: {projectDir}");

            var options = new WebMinifierOptions();
            if (arguments.TryGetValue("--options", out string? optionsPath))
            {
                foreach (string line in await fileUtil.ReadAsLines(Path.GetFullPath(optionsPath, projectDir),
                             log: false, cancellationToken: cancellationToken).NoSync())
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    int separator = line.IndexOf('=');
                    if (separator < 0)
                        throw new ArgumentException($"Invalid setting: {line}");
                    string key = line[..separator].Trim();
                    string value = line[(separator + 1)..].Trim();
                    switch (key)
                    {
                        case "folder" when value.Length > 0:
                            options.Folders.Add(value);
                            break;
                        case "excludeFolder" when value.Length > 0:
                            options.ExcludeFolders.Add(value);
                            break;
                        case "cssEnabled":
                            options.CssEnabled = bool.Parse(value);
                            break;
                        case "jsEnabled":
                            options.JsEnabled = bool.Parse(value);
                            break;
                        case "recursive":
                            options.Recursive = bool.Parse(value);
                            break;
                        default:
                            throw new ArgumentException($"Unknown or empty setting: {key}");
                    }
                }
            }

            if (options.Folders.Count == 0)
                options.Folders.Add("wwwroot");

            string cachePath = arguments.TryGetValue("--outputs", out string? manifestPath)
                ? Path.GetFullPath(manifestPath, projectDir) + ".cache"
                : Path.Combine(projectDir, "obj", "Soenneker.Gen.Web.Minifier.cache");
            var cache = new Dictionary<string, string>(_pathComparer);
            bool cacheLoaded = false;
            try
            {
                if (await fileUtil.Exists(cachePath, cancellationToken).NoSync())
                {
                    var entries = JsonUtil.Deserialize<Dictionary<string, string>>(await fileUtil.Read(cachePath, log: false, cancellationToken: cancellationToken).NoSync());
                    if (entries is not null)
                    {
                        cache = new Dictionary<string, string>(entries, _pathComparer);
                        cacheLoaded = true;
                    }
                }
            }
            catch (JsonException) { /* An invalid cache is rebuilt. */ }
            catch (IOException) { /* An unavailable cache is rebuilt. */ }

            // The build ID covers our code; the dependency manifest covers package/tool updates.
            string depsPath = Path.ChangeExtension(typeof(WebMinifierWriteRunner).Assembly.Location, ".deps.json");
            string identity = $"{typeof(WebMinifierWriteRunner).Module.ModuleVersionId}\n{cssMinifier.GetType().Module.ModuleVersionId}\n{javaScriptMinifier.GetType().Module.ModuleVersionId}\n";
            var digest = new byte[SHA256.HashSizeInBytes];
            string toolHash;
            if (await fileUtil.Exists(depsPath, cancellationToken).NoSync())
            {
                await HashFile(depsPath, digest, cancellationToken, identity).NoSync();
                toolHash = Convert.ToHexString(digest);
            }
            else
                toolHash = Hash(identity);
            var updatedCache = new Dictionary<string, string>(cache.Count, _pathComparer);
            int skipped = 0;
            var outputs = manifestPath is null ? null : new List<string>(cache.Count);
            int processed = 0;
            var visited = new HashSet<string>(_pathComparer);
            var inputs = new List<string>();
            foreach (string folder in options.Folders)
            {
                inputs.Clear();
                await Scan(Path.GetFullPath(folder, projectDir), projectDir, options, visited, inputs, cancellationToken).NoSync();
                foreach (string input in inputs)
                {
                    bool css = Path.GetExtension(input.AsSpan()).Equals(".css", StringComparison.OrdinalIgnoreCase);
                    string output = Path.ChangeExtension(input, css ? ".min.css" : ".min.js");
                    processed++;
                    bool outputExists = await fileUtil.Exists(output, cancellationToken).NoSync();
                    if (outputExists &&
                        (File.GetAttributes(output) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException($"Refusing to overwrite a linked output: {output}");
                    if (outputExists && cache.TryGetValue(input, out string? cached) && cached?.Length == 3 * HashLength &&
                        cached.StartsWith(toolHash, StringComparison.Ordinal) &&
                        await MatchesFile(input, digest, cached, HashLength, cancellationToken).NoSync() &&
                        await MatchesFile(output, digest, cached, 2 * HashLength, cancellationToken).NoSync())
                    {
                        updatedCache[input] = cached;
                        outputs?.Add(Path.GetRelativePath(projectDir, output));
                        skipped++;
                        continue;
                    }
                    string source = await fileUtil.Read(input, log: false, cancellationToken: cancellationToken).NoSync();
                    string? existing = outputExists
                        ? await fileUtil.Read(output, log: false, cancellationToken: cancellationToken).NoSync()
                        : null;
                    string minified = css
                        ? await cssMinifier.Minify(source, cancellationToken).NoSync()
                        : await javaScriptMinifier.Minify(source, cancellationToken).NoSync();
                    if (existing != minified)
                        await fileUtil.WriteAtomically(output, minified, log: false, cancellationToken: cancellationToken)
                                      .NoSync();
                    updatedCache[input] = BuildFingerprint(toolHash, source, minified);
                    outputs?.Add(Path.GetRelativePath(projectDir, output));
                }
            }

            if (outputs is not null)
            {
                string outputsPath = Path.GetFullPath(manifestPath!, projectDir);
                string outputManifest = string.Join(Environment.NewLine, outputs) + (outputs.Count > 0 ? Environment.NewLine : string.Empty);
                string? previousManifest = null;
                if (await fileUtil.Exists(outputsPath, cancellationToken).NoSync())
                {
                    try
                    {
                        previousManifest = await fileUtil.Read(outputsPath, log: false, cancellationToken: cancellationToken).NoSync();
                    }
                    catch (IOException) { /* Replace an unreadable manifest. */ }
                    catch (UnauthorizedAccessException) { /* Replacement can still succeed in a writable directory. */ }
                }
                if (previousManifest != outputManifest)
                {
                    await directoryUtil.Create(Path.GetDirectoryName(outputsPath)!, log: false, cancellationToken: cancellationToken).NoSync();
                    await fileUtil.WriteAtomically(outputsPath, outputManifest, log: false, cancellationToken: cancellationToken).NoSync();
                }
            }

            if (!cacheLoaded || skipped != processed || updatedCache.Count != cache.Count)
            {
                await directoryUtil.Create(Path.GetDirectoryName(cachePath)!, log: false,
                    cancellationToken: cancellationToken).NoSync();
                string cacheJson = JsonUtil.Serialize(updatedCache) ?? throw new InvalidOperationException("Failed to serialize the minifier cache.");
                await fileUtil.WriteAtomically(cachePath, cacheJson, log: false, cancellationToken: cancellationToken).NoSync();
            }

            Console.WriteLine($"WebMinifier: minified {processed - skipped} asset(s), skipped {skipped} unchanged asset(s).");
            return 0;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await Console.Error.WriteLineAsync($"WebMinifier: {exception.Message}").NoSync();
            return 1;
        }
    }

    private const int ChunkSize = 8192;

    private async ValueTask<bool> MatchesFile(string path, byte[] digest, string cached, int offset, CancellationToken cancellationToken)
    {
        await HashFile(path, digest, cancellationToken).NoSync();
        Span<char> hex = stackalloc char[HashLength];
        return Convert.TryToHexString(digest, hex, out _) && hex.SequenceEqual(cached.AsSpan(offset, HashLength));
    }

    private async ValueTask HashFile(string path, byte[] digest, CancellationToken cancellationToken, string? prefix = null)
    {
        // Preserve the decoded text fingerprint for BOMs and surrogate pairs across read boundaries.
        await using FileStream stream = fileUtil.OpenRead(path, log: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Encoder encoder = Encoding.UTF8.GetEncoder();
        char[] chars = ArrayPool<char>.Shared.Rent(ChunkSize);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(ChunkSize));
        try
        {
            if (prefix is not null)
                hash.AppendData(buffer, 0, Encoding.UTF8.GetBytes(prefix, buffer));

            int count;
            do
            {
                count = await reader.ReadAsync(chars.AsMemory(0, ChunkSize), cancellationToken).NoSync();
                int written = encoder.GetBytes(chars.AsSpan(0, count), buffer, flush: count == 0);
                hash.AppendData(buffer, 0, written);
            } while (count != 0);

            hash.GetHashAndReset(digest);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string BuildFingerprint(string toolHash, string source, string minified) =>
        string.Create(3 * HashLength, (toolHash, source, minified), static (destination, state) =>
        {
            state.toolHash.AsSpan().CopyTo(destination);
            WriteHash(state.source, destination.Slice(HashLength, HashLength));
            WriteHash(state.minified, destination[(2 * HashLength)..]);
        });

    private static string Hash(string value) => string.Create(HashLength, value, static (destination, text) => WriteHash(text, destination));

    private static void WriteHash(string value, Span<char> destination)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        if (value.Length <= 160)
        {
            Span<byte> utf8 = stackalloc byte[512];
            int written = Encoding.UTF8.GetBytes(value, utf8);
            SHA256.HashData(utf8[..written], digest);
            Convert.TryToHexString(digest, destination, out _);
            return;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(Math.Min(value.Length, ChunkSize)));
        try
        {
            ReadOnlySpan<char> remaining = value;
            while (!remaining.IsEmpty)
            {
                int count = Math.Min(remaining.Length, ChunkSize);
                if (count < remaining.Length && char.IsHighSurrogate(remaining[count - 1]))
                    count--;
                hash.AppendData(buffer, 0, Encoding.UTF8.GetBytes(remaining[..count], buffer));
                remaining = remaining[count..];
            }

            hash.GetHashAndReset(digest);
            Convert.TryToHexString(digest, destination, out _);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async ValueTask Scan(string folder, string projectDir, WebMinifierOptions options,
        HashSet<string> visited, List<string> inputs, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!await directoryUtil.Exists(folder, cancellationToken).NoSync() ||
            !visited.Add(Path.TrimEndingDirectorySeparator(folder)) ||
            (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0 || IsExcluded(folder, projectDir, options))
            return;

        List<string> candidates = await directoryUtil.GetFilesByExtension(folder, string.Empty, recursive: false,
            cancellationToken: cancellationToken).NoSync();
        candidates.Sort(_pathComparer);
        foreach (string file in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(file.AsSpan());
            if (!((options.CssEnabled && extension.Equals(".css", StringComparison.OrdinalIgnoreCase)) ||
                  (options.JsEnabled && extension.Equals(".js", StringComparison.OrdinalIgnoreCase)))) continue;
            if (!Path.GetFileNameWithoutExtension(file.AsSpan()).EndsWith(".min", StringComparison.OrdinalIgnoreCase) &&
                (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                inputs.Add(file);
        }

        if (!options.Recursive) return;
        List<string> directories = await directoryUtil.GetAllDirectories(folder, cancellationToken).NoSync();
        directories.Sort(_pathComparer);
        foreach (string child in directories)
            await Scan(child, projectDir, options, visited, inputs, cancellationToken).NoSync();
    }

    private static bool IsExcluded(string folder, string projectDir, WebMinifierOptions options)
    {
        string? relative = null;
        StringComparison comparison = RuntimeUtil.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (string excluded in options.ExcludeFolders)
        {
            if (!Path.IsPathRooted(excluded) && !excluded.Contains('/') && !excluded.Contains('\\'))
            {
                relative ??= Path.GetRelativePath(projectDir, folder);
                ReadOnlySpan<char> path = relative;
                foreach (Range range in path.SplitAny(RuntimeUtil.IsWindows() ? "/\\" : "/"))
                {
                    if (path[range].Equals(excluded, comparison))
                        return true;
                }
            }
            else
            {
                string excludedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(excluded, projectDir));
                if (_pathComparer.Equals(folder, excludedPath) || folder.StartsWith(
                        excludedPath + Path.DirectorySeparatorChar,
                        RuntimeUtil.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }
}
