using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using ProjectWarehouse.Server.Features.PrintPlanning.Domain;
using ProjectWarehouse.Server.Features.PrintPlanning.Models;

namespace ProjectWarehouse.Server.Features.PrintPlanning.Integrations.FlashForge;

internal sealed class FlashForgeCredentials(IDataProtectionProvider provider, ILogger<FlashForgeCredentials> logger)
{
    public const string Purpose = "FlashForge.PrinterCheckCode";
    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    internal string Protect(string checkCode) => _protector.Protect(checkCode);

    internal GatewayPrinterRequest? Read(Printer printer)
    {
        if (printer is not { Ip: { } ip, SerialNumber: { } serial, ProtectedCheckCode: { } protectedCode })
            return null;

        try
        {
            return new GatewayPrinterRequest { Ip = ip, SerialNumber = serial, CheckCode = _protector.Unprotect(protectedCode) };
        }
        catch (CryptographicException)
        {
            logger.LogWarning("Cannot open the check code for printer {PrinterId}", printer.Id);
            return null;
        }
    }
}
