using System.Security.Cryptography;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Files;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintGCodeService(IDataFileFactory files) : IPrintGCodeService
{
    public const int MaxFileSizeBytes = 100 * 1024 * 1024;

    public async Task<(DataFile? File, string? Sha256, PrintGCodeMetadata? Metadata, AppProblemDetails? Error)> StoreAsync(
        IFormFile? input, Guid? createdById, CancellationToken ct)
    {
        if (input is null || input.Length == 0)
            return (null, null, null, AppProblems.UnprocessableEntity("file", ErrorCode.DataFileEmpty, "File is empty."));

        if (input.Length > MaxFileSizeBytes)
            return (null, null, null, AppProblems.UnprocessableEntity("file", ErrorCode.DataFileTooLarge,
                "File exceeds the upload limit.", new Dictionary<string, object> { ["maxBytes"] = MaxFileSizeBytes }));

        var fileName = DataFileNames.Sanitize(input.FileName);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        await using var content = input.OpenReadStream();
        var header = new byte[FileSignatures.HeaderLength];
        var count = await content.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (extension is not (".gcode" or ".gco") || FileSignatures.Detect(header.AsSpan(0, count)) != FileFamily.Text)
            return (null, null, null, AppProblems.UnprocessableEntity("file", ErrorCode.DataFileTypeNotAllowed,
                "Upload a text G-code file.", new Dictionary<string, object> { ["allowed"] = ".gcode, .gco" }));

        content.Position = 0;
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct));
        content.Position = 0;

        var metadata = await PrintGCodeMetadataReader.ReadAsync(content, ct);
        content.Position = 0;

        try
        {
            var file = await files.CreateAsync(content, DataFile.PrintGCodeContentType, fileName,
                input.Length, createdById, ct: ct);
            return (file, sha256, metadata, null);
        }
        catch (DataFileStorageException)
        {
            return (null, null, null, AppProblems.UnprocessableEntity(
                "file", ErrorCode.DataFileStorageError, "Failed to store the file."));
        }
    }
}
