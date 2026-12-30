using FluentAssertions;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Correção de 30/12/2026: a aba FINANCEIRO é padrão,
/// sempre visível no portal do vendedor. Antes ela só
/// existia se a chamada financeiro/status desse certo
/// e a flag do módulo estivesse ligada; qualquer falha
/// (cache do service worker, erro no BFF) escondia o
/// menu em silêncio. O service worker, por sua vez,
/// cacheava GETs de rotas da API do portal
/// (financeiro/* etc.) e chegou a servir o HTML da
/// página no lugar da resposta da API.
/// </summary>
public class MenuFinanceiroPadraoTests
{
    [Fact]
    public void NavMenu_FinanceiroSempreVisivelSemChamadaDeStatus()
    {
        var navMenu = LerArquivo(
            "src", "LicenciamentoSoftware.Web",
            "Layout", "NavMenu.razor");

        navMenu.Contains(
                "ADMINISTRATIVO", StringComparison.Ordinal)
            .Should().BeTrue(
                "a seção administrativa se chama " +
                "ADMINISTRATIVO");
        navMenu.Contains(
                "NAVEGAÇÃO", StringComparison.Ordinal)
            .Should().BeFalse(
                "o rótulo antigo NAVEGAÇÃO não existe mais");
        navMenu.Contains(
                "FINANCEIRO", StringComparison.Ordinal)
            .Should().BeTrue();
        navMenu.Contains(
                "/financeiro/contratos",
                StringComparison.Ordinal)
            .Should().BeTrue(
                "a aba Financeiro é padrão, como " +
                "Dashboard, Clientes e Licenças");

        navMenu.Contains(
                "_moduloFinanceiroAtivo",
                StringComparison.Ordinal)
            .Should().BeFalse(
                "o menu não pode depender da flag " +
                "do módulo para existir");
        navMenu.Contains(
                "StatusAsync", StringComparison.Ordinal)
            .Should().BeFalse(
                "o menu não pode depender de uma " +
                "chamada de status para aparecer");
    }

    [Fact]
    public void NavMenu_ProvedorPixContinuaSoParaAdministrador()
    {
        var navMenu = LerArquivo(
            "src", "LicenciamentoSoftware.Web",
            "Layout", "NavMenu.razor");

        var provedorPix = navMenu.IndexOf(
            "/financeiro/provedor-pix",
            StringComparison.Ordinal);
        var inicioAuthorize = navMenu.LastIndexOf(
            "AuthorizeView Roles=\"AdministradorCliente\"",
            provedorPix, StringComparison.Ordinal);
        var fimAuthorize = navMenu.IndexOf(
            "</AuthorizeView>", provedorPix,
            StringComparison.Ordinal);

        provedorPix.Should().BeGreaterThan(-1);
        inicioAuthorize.Should().BeGreaterThan(-1,
            "só o item Provedor Pix fica restrito ao " +
            "AdministradorCliente, como antes");
        fimAuthorize.Should().BeGreaterThan(provedorPix);
    }

    [Fact]
    public void ServiceWorker_NuncaCacheiaChamadaDeApi()
    {
        var serviceWorker = LerArquivo(
            "src", "LicenciamentoSoftware.Web",
            "wwwroot", "service-worker.js");

        serviceWorker.Contains(
                "licensemanager-v2", StringComparison.Ordinal)
            .Should().BeTrue(
                "a versão nova purga o cache v1, que " +
                "pode conter respostas de API");
        serviceWorker.Contains(
                "licensemanager-v1", StringComparison.Ordinal)
            .Should().BeFalse();

        serviceWorker.Contains(
                "headers.has('Authorization')",
                StringComparison.Ordinal)
            .Should().BeTrue(
                "chamada de API do portal se distingue " +
                "da navegação de mesmo caminho pelo " +
                "header Authorization e nunca é cacheada");
        serviceWorker.Contains(
                "'/validacao/'", StringComparison.Ordinal)
            .Should().BeTrue(
                "rota pública de API também fica fora " +
                "do cache, mesmo sem Authorization");
        serviceWorker.Contains(
                "ehAssetEstatico", StringComparison.Ordinal)
            .Should().BeTrue(
                "só asset estático entra no cache");
    }

    private static string LerArquivo(
        string parte1, string parte2,
        string parte3, string parte4)
    {
        var caminho = Path.Combine(
            RaizDoRepositorio(),
            parte1, parte2, parte3, parte4);
        return File.ReadAllText(caminho);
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
