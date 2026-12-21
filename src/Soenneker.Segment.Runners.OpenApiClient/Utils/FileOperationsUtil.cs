using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Soenneker.Extensions.String;
using Soenneker.Git.Util.Abstract;
using Soenneker.Segment.Runners.OpenApiClient.Utils.Abstract;
using Soenneker.Utils.Dotnet.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.Process.Abstract;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.ValueTask;
using Soenneker.Kiota.Util.Abstract;
using Soenneker.OpenApi.Fixer.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Download.Abstract;
using Soenneker.Utils.Yaml.Abstract;
using System.Collections.Generic;

namespace Soenneker.Segment.Runners.OpenApiClient.Utils;

/// <inheritdoc cref="IFileOperationsUtil" />
public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private static readonly Action<ILogger, string, Exception?> _fileDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted file: {FilePath}");
    private static readonly Action<ILogger, string, Exception?> _directoryDeleted =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Deleted empty directory: {DirectoryPath}");

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IConfiguration _configuration;
    private readonly IGitUtil _gitUtil;
    private readonly IDotnetUtil _dotnetUtil;
    private readonly IKiotaUtil _kiotaUtil;
    private readonly IOpenApiFixer _openApiFixer;
    private readonly IFileDownloadUtil _fileDownloadUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IYamlUtil _yamlUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IConfiguration configuration, IGitUtil gitUtil, IDotnetUtil dotnetUtil,
        IFileDownloadUtil fileDownloadUtil, IFileUtil fileUtil, IDirectoryUtil directoryUtil, IKiotaUtil kiotaUtil, IOpenApiFixer openApiFixer,
        IYamlUtil yamlUtil)
    {
        _logger = logger;
        _configuration = configuration;
        _gitUtil = gitUtil;
        _dotnetUtil = dotnetUtil;
        _kiotaUtil = kiotaUtil;
        _openApiFixer = openApiFixer;
        _fileDownloadUtil = fileDownloadUtil;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
        _yamlUtil = yamlUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken = default)
    {
        string gitDirectory = await _gitUtil.CloneToTempDirectory($"https://github.com/soenneker/{Constants.Library.ToLowerInvariantFast()}", cancellationToken: cancellationToken);

        try
        {
            string targetFilePath = Path.Combine(gitDirectory, "openapi.json");

            await _fileUtil.DeleteIfExists(targetFilePath, cancellationToken: cancellationToken);

            string openApiDocumentUrl = _configuration["Segment:ClientGenerationUrl"] ?? "https://docs.segmentapis.com";

            string? filePath = await _fileDownloadUtil.Download(openApiDocumentUrl,
                targetFilePath, fileExtension: ".json", cancellationToken: cancellationToken);

            if (filePath == null)
                throw new InvalidOperationException("Segment OpenAPI document download failed.");

            string rawDocument = await ReadPossiblyGzippedText(filePath, cancellationToken);
            ReadOnlySpan<char> trimmedDocument = rawDocument.AsSpan().TrimStart();

            if (trimmedDocument.StartsWith("<"))
            {
                await ExtractOpenApiFromRedoclyState(openApiDocumentUrl, rawDocument, gitDirectory, targetFilePath, cancellationToken);
                filePath = targetFilePath;
                rawDocument = await ReadPossiblyGzippedText(filePath, cancellationToken);
                trimmedDocument = rawDocument.AsSpan().TrimStart();
            }

            if (trimmedDocument.IsEmpty || trimmedDocument[0] is not ('{' or '['))
            {
                string convertedFilePath = Path.Combine(gitDirectory, "openapi.converted.json");
                await _fileUtil.DeleteIfExists(convertedFilePath, cancellationToken: cancellationToken);
                await _yamlUtil.SaveAsJson(filePath, convertedFilePath, cancellationToken: cancellationToken);
                filePath = convertedFilePath;
            }

            string fixedFilePath = Path.Combine(gitDirectory, "openapi.fixed.json");
            await _fileUtil.DeleteIfExists(fixedFilePath, cancellationToken: cancellationToken);
            await _openApiFixer.Fix(filePath, fixedFilePath, cancellationToken).NoSync();

            await _kiotaUtil.EnsureInstalled(cancellationToken);

            string srcDirectory = Path.Combine(gitDirectory, "src", Constants.Library);

            await DeleteAllExceptCsproj(srcDirectory, cancellationToken);

            await _kiotaUtil.Generate(fixedFilePath, "SegmentOpenApiClient", Constants.Library, gitDirectory, cancellationToken).NoSync();
        await _openApiFixer.SanitizeGeneratedEnumMembers(srcDirectory, cancellationToken).NoSync();

            await BuildAndPush(gitDirectory, srcDirectory, cancellationToken).NoSync();
        }
        finally
        {
            try
            {
                await _directoryUtil.DeleteIfExists(gitDirectory, CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Could not remove temporary clone {GitDirectory}", gitDirectory);
            }
        }
    }

    private async ValueTask ExtractOpenApiFromRedoclyState(string documentationUrl, string html, string gitDirectory, string targetFilePath,
        CancellationToken cancellationToken)
    {
        Match assetMatch = Regex.Match(html, @"(?:src|href)=[""'](?<path>[^""']*redocly-state-[^""']+\.js)[""']", RegexOptions.IgnoreCase);

        if (!assetMatch.Success)
            throw new InvalidOperationException("Segment's Redocly state asset could not be found in the documentation page.");

        string stateAssetUrl = new Uri(new Uri(documentationUrl), assetMatch.Groups["path"].Value).AbsoluteUri;
        string stateFilePath = Path.Combine(gitDirectory, "redocly-state.js");

        try
        {
            string? downloadedStatePath = await _fileDownloadUtil.Download(stateAssetUrl, stateFilePath, fileExtension: ".js",
                cancellationToken: cancellationToken);

            if (downloadedStatePath == null)
                throw new InvalidOperationException("Segment's Redocly state asset download failed.");

            string stateScript = await ReadPossiblyGzippedText(downloadedStatePath, cancellationToken);
            Match payloadMatch = Regex.Match(stateScript, @"JSON\.parse\((?<payload>""(?:\\.|[^""\\])*"")\)", RegexOptions.Singleline);

            if (!payloadMatch.Success)
                throw new InvalidOperationException("Segment's Redocly state payload could not be located.");

            string? stateJson = JsonSerializer.Deserialize(payloadMatch.Groups["payload"].ValueSpan, AotJsonContext.Get<string>());

            if (stateJson == null)
                throw new InvalidOperationException("Segment's Redocly state payload was empty.");

            using JsonDocument stateDocument = JsonDocument.Parse(stateJson);
            JsonElement openApi = stateDocument.RootElement.GetProperty("definition").GetProperty("data");

            if (!openApi.TryGetProperty("openapi", out _))
                throw new InvalidOperationException("Segment's Redocly state did not contain an OpenAPI document.");

            await _fileUtil.Write(targetFilePath, openApi.GetRawText(), cancellationToken: cancellationToken);
        }
        finally
        {
            await _fileUtil.DeleteIfExists(stateFilePath, cancellationToken: cancellationToken);
        }
    }

    private async ValueTask<string> ReadPossiblyGzippedText(string filePath, CancellationToken cancellationToken)
    {
        await using FileStream fileStream = _fileUtil.OpenRead(filePath, log: false);
        int firstByte = fileStream.ReadByte();
        int secondByte = fileStream.ReadByte();
        fileStream.Position = 0;

        Stream contentStream = firstByte == 0x1F && secondByte == 0x8B
            ? new GZipStream(fileStream, CompressionMode.Decompress)
            : fileStream;

        await using (contentStream)
        using (var reader = new StreamReader(contentStream))
        {
            return await reader.ReadToEndAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Deletes generated files beneath the directory while preserving C# project files.
    /// </summary>
    /// <param name="directoryPath">Root directory whose generated contents should be removed.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task that completes after the targeted files have been deleted.</returns>
    public async ValueTask DeleteAllExceptCsproj(string directoryPath, CancellationToken cancellationToken = default)
    {
        if (!(await _directoryUtil.Exists(directoryPath, cancellationToken)))
            throw new DirectoryNotFoundException($"Generated source directory does not exist: {directoryPath}");

        List<string> files = await _directoryUtil.GetFilesByExtension(directoryPath, "", true, cancellationToken);
        foreach (string file in files)
        {
            if (!file.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                await _fileUtil.Delete(file, ignoreMissing: true, log: false, cancellationToken);
                _fileDeleted(_logger, file, null);
            }
        }

        List<string> dirs = await _directoryUtil.GetAllDirectoriesRecursively(directoryPath, cancellationToken);
        // Process children before parents without allocating LINQ sorting buffers.
        dirs.Sort(static (left, right) => right.Length.CompareTo(left.Length));
        foreach (string dir in dirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!System.IO.Directory.EnumerateFileSystemEntries(dir).Any())
            {
                await _directoryUtil.Delete(dir, cancellationToken);
                _directoryDeleted(_logger, dir, null);
            }
        }
    }

    private async ValueTask BuildAndPush(string gitDirectory, string srcDirectory, CancellationToken cancellationToken)
    {
        string projFilePath = Path.Combine(srcDirectory, Constants.Library + ".csproj");

        bool successful = await _dotnetUtil.Build(projFilePath, true, "Release", restore: true, cancellationToken: cancellationToken);

        if (!successful)
            throw new InvalidOperationException($"Build failed for {Constants.Library}.");

        string gitHubToken = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(gitDirectory, $"Update {Constants.Library}", gitHubToken, name, email, cancellationToken);
    }
}
