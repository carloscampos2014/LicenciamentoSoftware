using LicenciamentoSoftware.Application.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;

namespace LicenciamentoSoftware.Infrastructure.Security;

/// <summary>
/// Protege o segredo TOTP com ASP.NET Core Data Protection.
/// O key ring é persistido conforme a configuração em ServiceCollectionExtensions
/// (DataProtection:KeysPath); sem ele, usa o default do ASP.NET Core.
/// ATENÇÃO: se as chaves do key ring se perderem, todos os segredos cifrados
/// ficam ilegíveis e o 2FA trava até reset pelo admin — manter backup do volume.
/// </summary>
public sealed class TotpSecretProtector : IProtetorSegredoTotp
{
    private readonly IDataProtector _protector;

    public TotpSecretProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector("LicenciamentoSoftware.TotpSecret.v1");
    }

    public string Proteger(string segredo) => _protector.Protect(segredo);

    public (string Segredo, bool EraLegado) Desproteger(string valor)
    {
        try
        {
            return (_protector.Unprotect(valor), false);
        }
        catch (CryptographicException)
        {
            // Segredo legado em texto claro (pré-correção do achado 2):
            // Base32 de 20 bytes gerado por TotpService.GerarSegredo — 32 chars A-Z2-7.
            if (EhSegredoLegado(valor))
                return (valor, true);

            throw;
        }
    }

    private static bool EhSegredoLegado(string valor)
    {
        if (valor.Length != 32)
            return false;

        foreach (var c in valor)
        {
            if ((c < 'A' || c > 'Z') && (c < '2' || c > '7'))
                return false;
        }

        return true;
    }
}
