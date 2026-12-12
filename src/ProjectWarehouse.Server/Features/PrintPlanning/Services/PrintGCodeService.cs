using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using ProjectWarehouse.Server.Domain;
using ProjectWarehouse.Server.Infrastructure;
using ProjectWarehouse.Server.Infrastructure.Files;
using ProjectWarehouse.Server.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Services;

public sealed class PrintGCodeService(IDataFileFactory files, IOptions<DataFilesOptions> options) : IPrintGCodeService
{
    public async Task<(DataFile? File, string? Sha256, AppProblemDetails? Error)> StoreAsync(
        IFormFile? input, Guid? createdById, CancellationToken ct)
    {
        if (input is null || input.Length == 0)
            return (null, null, AppProblems.UnprocessableEntity("file", ErrorCode.DataFileEmpty, "File is empty."));

        var maxBytes = options.Value.MaxFileSizeBytes;
        if (input.Length > maxBytes)
            return (null, null, AppProblems.UnprocessableEntity("file", ErrorCode.DataFileTooLarge,
                "File exceeds the upload limit.", new Dictionary<string, object> { ["maxBytes"] = maxBytes }));

        var fileName = DataFileNames.Sanitize(input.FileName);
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        await using var content = input.OpenReadStream();
        var header = new byte[FileSignatures.HeaderLength];
        var count = await content.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct);
        if (extension is not (".gcode" or ".gco") || FileSignatures.Detect(header.AsSpan(0, count)) != FileFamily.Text)
            return (null, null, AppProblems.UnprocessableEntity("file", ErrorCode.DataFileTypeNotAllowed,
                "Upload a text G-code file.", new Dictionary<string, object> { ["allowed"] = ".gcode, .gco" }));

        content.Position = 0;
        var sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(content, ct));
        content.Position = 0;

        try
        {
            var file = await files.CreateAsync(content, DataFile.PrintGCodeContentType, fileName,
                input.Length, createdById, ct: ct);
            return (file, sha256, null);
        }
        catch (DataFileStorageException)
        {
            return (null, null, AppProblems.UnprocessableEntity(
                "file", ErrorCode.DataFileStorageError, "Failed to store the file."));
        }
    }
}
