using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using Microsoft.AspNetCore.DataProtection;

namespace LicenciamentoSoftware.Infrastructure.Security;

/// <summary>
/// Protege a credencial do provedor Pix com ASP.NET
/// Core Data Protection, finalidade própria (Fase 4,
/// tarefa 4.2, decisão G3) — mesmo padrão do segredo
/// TOTP, propósito separado para um não abrir o outro.
/// ATENÇÃO: se as chaves do key ring se perderem, as
/// credenciais cifradas ficam ilegíveis e cada
/// vendedor recadastra a dele colando de novo —
/// manter backup do volume de chaves.
/// </summary>
public sealed class CredencialProvedorProtector
    : IProtetorCredencialProvedor
{
    private readonly IDataProtector _protector;

    public CredencialProvedorProtector(
        IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(
            "LicenciamentoSoftware.CredencialProvedorPix.v1");
    }

    public string Proteger(string valor) =>
        _protector.Protect(valor);

    public string Desproteger(string valorProtegido) =>
        _protector.Unprotect(valorProtegido);
}
