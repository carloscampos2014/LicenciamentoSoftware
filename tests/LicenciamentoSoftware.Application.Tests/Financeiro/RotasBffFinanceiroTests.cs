using System.Text.Json;
using FluentAssertions;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Rota do módulo financeiro no BFF (correção de
/// 28/12/2026): sem a rota financeiro-route no YARP,
/// toda chamada do portal para financeiro/* voltava
/// 404 no BFF e o menu Financeiro se escondia em
/// silêncio, mesmo com a flag do vendedor ligada.
/// A rota exige o header Authorization para não
/// capturar a navegação do navegador nas páginas
/// Blazor de mesmo caminho (/financeiro/contratos
/// etc.), como as demais rotas autenticadas.
/// </summary>
public class RotasBffFinanceiroTests
{
    [Fact]
    public void RotaFinanceiro_ExisteNoBffExigindoAuthorization()
    {
        var caminho = Path.Combine(
            RaizDoRepositorio(), "src",
            "LicenciamentoSoftware.Web.Server",
            "appsettings.json");
        using var documento = JsonDocument.Parse(
            File.ReadAllText(caminho));

        var rotas = documento.RootElement
            .GetProperty("ReverseProxy")
            .GetProperty("Routes");

        rotas.TryGetProperty(
                "financeiro-route", out var rota)
            .Should().BeTrue(
                "sem a rota, o portal recebe 404 do BFF " +
                "em financeiro/* e o menu some");

        rota.GetProperty("ClusterId").GetString()
            .Should().Be("api-cluster");

        var match = rota.GetProperty("Match");
        match.GetProperty("Path").GetString()
            .Should().Be("/financeiro/{**catch-all}");

        var headers = match.GetProperty("Headers")
            .EnumerateArray().ToList();
        headers.Should().ContainSingle()
            .Which.GetProperty("Name").GetString()
            .Should().Be("Authorization");
        headers[0].GetProperty("Mode").GetString()
            .Should().Be("Exists");
    }

    private static string RaizDoRepositorio()
    {
        var diretorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (diretorio is not null)
        {
            if (File.Exists(Path.Combine(
                    diretorio.FullName, "src",
                    "LicenciamentoSoftware.Api",
                    "appsettings.json")))
            {
                return diretorio.FullName;
            }
            diretorio = diretorio.Parent;
        }
        throw new InvalidOperationException(
            "Raiz do repositório não encontrada a partir de " +
            AppContext.BaseDirectory);
    }
}
