using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BaGet.Protocol;
using BaGet.Protocol.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace Mirror
{
    public class PackageMetadataWorker
    {
        private const int MaxPackageIdLength = 100;
        private const int MaxMetadataFileNameBytes = 255;
        private const string MetadataFileExtension = ".json";
        private const string UnsafeFileNameCharacters = "\"<>|:*?\\/";

        private readonly NuGetClientFactory _factory;
        private readonly JsonSerializer _json;
        private readonly IOptionsSnapshot<MirrorOptions> _options;
        private readonly ILogger<PackageMetadataWorker> _logger;

        public PackageMetadataWorker(
            NuGetClientFactory factory,
            IOptionsSnapshot<MirrorOptions> options,
            ILogger<PackageMetadataWorker> logger)
        {
            _factory = factory;
            _json = new JsonSerializer();
            _options = options;
            _logger = logger;
        }

        public async Task WorkAsync(
            ChannelReader<string> packageIdReader,
            CancellationToken cancellationToken)
        {
            var client = _factory.CreatePackageMetadataClient();
            var metadataPath = Path.GetFullPath(Path.Combine(_options.Value.IndexPath, "metadata"));
            var metadataPathPrefix = metadataPath.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var pathComparison = Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            _logger.LogInformation(
                "Indexing package metadata to path {MetadataPath} using {ConsumerWorkers} workers...",
                metadataPath,
                _options.Value.ConsumerWorkers);

            Directory.CreateDirectory(metadataPath);

            var tasks = Enumerable
                .Repeat(0, _options.Value.ConsumerWorkers)
                .Select(async _ =>
                {
                    await Task.Yield();

                    while (await packageIdReader.WaitToReadAsync(cancellationToken))
                    {
                        while (packageIdReader.TryRead(out var packageId))
                        {
                            if (string.IsNullOrEmpty(packageId))
                            {
                                LogSkippedPackage(packageId, "the ID is empty");
                                continue;
                            }

                            if (packageId.Length > MaxPackageIdLength)
                            {
                                LogSkippedPackage(packageId, "the ID exceeds 100 characters");
                                continue;
                            }

                            if (HasUnsafeFileNameCharacters(packageId))
                            {
                                LogSkippedPackage(packageId, "the ID contains unsafe filename characters");
                                continue;
                            }

                            var normalizedPackageId = packageId.ToLowerInvariant();
                            if (Encoding.UTF8.GetByteCount(normalizedPackageId) + MetadataFileExtension.Length
                                > MaxMetadataFileNameBytes)
                            {
                                LogSkippedPackage(packageId, "the metadata filename exceeds 255 UTF-8 bytes");
                                continue;
                            }

                            string path;
                            try
                            {
                                path = Path.GetFullPath(
                                    Path.Combine(metadataPath, normalizedPackageId + MetadataFileExtension));
                            }
                            catch (Exception e) when (
                                e is ArgumentException
                                || e is NotSupportedException
                                || e is PathTooLongException)
                            {
                                LogSkippedPackage(packageId, "the metadata path is invalid");
                                continue;
                            }

                            if (!path.StartsWith(metadataPathPrefix, pathComparison))
                            {
                                LogSkippedPackage(packageId, "the metadata path resolves outside the output directory");
                                continue;
                            }

                            var done = false;
                            while (!done)
                            {
                                try
                                {
                                    _logger.LogDebug("Processing package {PackageId}...", packageId);

                                    var index = await GetInlinedRegistrationIndexOrNullAsync(client, packageId, cancellationToken);

                                    using var filestream = new FileStream(path, FileMode.Create);
                                    using var writer = new StreamWriter(filestream);

                                    _json.Serialize(writer, index);
                                    done = true;

                                    _logger.LogDebug("Processed package {PackageId}", packageId);
                                }
                                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                                {
                                    _logger.LogError(e, "Retrying package {PackageId} in 5 seconds...", packageId);
                                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                                }
                            }

                        }
                    }
                });

            await Task.WhenAll(tasks);

            _logger.LogInformation("Done processing package metadata.");
        }

        private static bool HasUnsafeFileNameCharacters(string packageId)
        {
            foreach (var character in packageId)
            {
                if (character < ' ' || UnsafeFileNameCharacters.IndexOf(character) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetPackageIdForLog(string packageId)
        {
            if (packageId == null)
            {
                return "<null>";
            }

            var value = packageId.Length <= MaxPackageIdLength
                ? packageId
                : packageId.Substring(0, MaxPackageIdLength) + "...";

            return JsonConvert.ToString(value);
        }

        private void LogSkippedPackage(string packageId, string reason)
        {
            _logger.LogWarning(
                "Skipping package ID {PackageId}: {Reason}.",
                GetPackageIdForLog(packageId),
                reason);
        }

        private async Task<RegistrationIndexResponse> GetInlinedRegistrationIndexOrNullAsync(
            IPackageMetadataClient client,
            string packageId,
            CancellationToken cancellationToken)
        {
            // Return the index directly if it is not or if all the pages are inlined.
            var index = await client.GetRegistrationIndexOrNullAsync(packageId, cancellationToken);
            if (index == null || index.Pages.All(p => p.ItemsOrNull != null))
            {
                return index;
            }

            // Create a new registration index response with inlined pages.
            var pages = new List<RegistrationIndexPage>();

            foreach (var pageItem in index.Pages)
            {
                if (pageItem.ItemsOrNull == null)
                {
                    var page = await client.GetRegistrationPageAsync(pageItem.RegistrationPageUrl, cancellationToken);

                    pages.Add(page);
                }
            }

            return new RegistrationIndexResponse
            {
                RegistrationIndexUrl = index.RegistrationIndexUrl,
                Type = index.Type,
                Count = index.Count,
                Pages = pages
            };
        }
    }
}
