using FluentAssertions;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Cryptography;

namespace LicenciamentoSoftware.Application.Tests.Security;

/// <summary>Achado 2: segredo TOTP protegido com Data Protection, com upgrade preguiçoso de legados.</summary>
public class TotpSecretProtectorTests
{
    private static TotpSecretProtector CriarProtetor() =>
        new(new EphemeralDataProtectionProvider());

    [Fact]
    public void ProtegerDesproteger_RoundTrip_RetornaSegredoOriginal()
    {
        var protetor = CriarProtetor();
        const string segredo = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";

        var protegido = protetor.Proteger(segredo);

        protegido.Should().NotBe(segredo);
        var (desprotegido, eraLegado) = protetor.Desproteger(protegido);
        desprotegido.Should().Be(segredo);
        eraLegado.Should().BeFalse();
    }

    [Fact]
    public void Desproteger_SegredoLegadoBase32_RetornaSegredoComEraLegado()
    {
        var protetor = CriarProtetor();
        // Formato de TotpService.GerarSegredo: Base32 de 20 bytes, 32 chars A-Z2-7.
        const string legado = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";

        var (segredo, eraLegado) = protetor.Desproteger(legado);

        segredo.Should().Be(legado);
        eraLegado.Should().BeTrue();
    }

    [Fact]
    public void Desproteger_ValorCorrompido_LancaCryptographicException()
    {
        var protetor = CriarProtetor();
        var protegido = protetor.Proteger("JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP");
        var corrompido = protegido[..^4] + "AAAA";

        var act = () => protetor.Desproteger(corrompido);

        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Desproteger_TextoCurtoSemFormatoLegado_LancaCryptographicException()
    {
        var protetor = CriarProtetor();

        var act = () => protetor.Desproteger("nao-e-um-segredo-valido");

        act.Should().Throw<CryptographicException>();
    }

    [Fact]
    public void Proteger_MesmoSegredo_GeraValoresDiferentes()
    {
        var protetor = CriarProtetor();
        const string segredo = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";

        var p1 = protetor.Proteger(segredo);
        var p2 = protetor.Proteger(segredo);

        p1.Should().NotBe(p2);
        protetor.Desproteger(p1).Segredo.Should().Be(segredo);
        protetor.Desproteger(p2).Segredo.Should().Be(segredo);
    }
}
