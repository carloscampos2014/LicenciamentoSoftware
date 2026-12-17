using System.Text.Json;
using FluentAssertions;

namespace LicenciamentoSoftware.Application.Tests.Financeiro;

/// <summary>
/// Agendamento do job que aplica os estágios 3 e 4
/// (Fase 5, tarefa 5.4, decisão H2): cron configurável
/// às 00:55 America/Sao_Paulo, depois da detecção de
/// estágios (00:45) e da conferência no provedor (00:50)
/// e antes dos avisos (01:00) — pagamento que o webhook
/// perdeu baixa antes de qualquer suspensão, e o aviso
/// do dia já conta o estágio aplicado (spec Fase 5,
/// seção 4.3, leitura A7).
/// </summary>
public class EstagiosAutomaticosCronTests
{
    private static readonly string[] ArquivosAppsettings =
        ["appsettings.json", "appsettings.Production.json"];

    [Fact]
    public void CronAplicacaoEstagios_0055EntreDeteccaoEAvisos()
    {
        var raiz = RaizDoRepositorio();
        foreach (var arquivo in ArquivosAppsettings)
        {
            var caminho = Path.Combine(
                raiz, "src", "LicenciamentoSoftware.Api", arquivo);
            using var documento = JsonDocument.Parse(
                File.ReadAllText(caminho));
            var hangfire = documento.RootElement
                .GetProperty("HangfireSettings");

            hangfire.GetProperty("CronDeteccaoEstagios")
                .GetString().Should().Be("45 0 * * *");
            hangfire.GetProperty("CronAplicacaoEstagios")
                .GetString().Should().Be("55 0 * * *");
            hangfire.GetProperty("CronAvisosCobranca")
                .GetString().Should().Be("0 1 * * *");
        }

        var registro = File.ReadAllText(Path.Combine(
            raiz, "src", "LicenciamentoSoftware.Api",
            "Configuration", "WebApplicationExtensions.cs"));
        registro.Should().Contain("aplicar-estagios-automaticos");
        registro.Should().Contain(
            "HangfireSettings:CronAplicacaoEstagios");
        registro.Should().Contain("\"55 0 * * *\"");
        registro.Should().Contain("America/Sao_Paulo");
        // Ordem no registro: conferência no provedor
        // (00:50) antes da aplicação (00:55), avisos
        // (01:00) depois.
        registro.IndexOf(
                "conferir-cobrancas-provedor",
                StringComparison.Ordinal)
            .Should().BeLessThan(registro.IndexOf(
                "aplicar-estagios-automaticos",
                StringComparison.Ordinal));
        registro.IndexOf(
                "aplicar-estagios-automaticos",
                StringComparison.Ordinal)
            .Should().BeLessThan(registro.IndexOf(
                "enviar-avisos-cobranca",
                StringComparison.Ordinal));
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
