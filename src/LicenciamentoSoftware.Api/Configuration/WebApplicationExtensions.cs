using Hangfire;
using LicenciamentoSoftware.Api.Middleware;
using LicenciamentoSoftware.Application.Jobs;
using LicenciamentoSoftware.Infrastructure.Jobs;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Scalar.AspNetCore;
using System.Net;

namespace LicenciamentoSoftware.Api.Configuration;

/// <summary>
/// Extensões de configuração do pipeline HTTP.
/// Centraliza a ordem de middlewares fora do Program.cs.
/// </summary>
internal static class WebApplicationExtensions
{
    internal static WebApplication UseApiPipeline(this WebApplication app)
    {
        // Forwarded headers — deve ser o PRIMEIRO middleware para que RemoteIpAddress
        // reflita o IP real do cliente quando a API está atrás do Nginx/proxy reverso.
        app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,

            // Cadeia de proxies: cliente -> Cloudflare -> Nginx (mesma VM) -> Kestrel.
            // ForwardLimit = 2 porque ha 2 saltos confiaveis (Nginx + Cloudflare).
            // Com o padrao (1), RemoteIpAddress seria o IP edge da Cloudflare, nao o do cliente.
            ForwardLimit = 2,

            // Nginx fala com o Kestrel via loopback (proxy_pass http://127.0.0.1:5016).
            KnownProxies =
            {
                IPAddress.Loopback,     // 127.0.0.1
                IPAddress.IPv6Loopback, // ::1
            },

            // Faixas publicadas pela Cloudflare em https://www.cloudflare.com/ips
            // (verificadas em 2026-12-10: 15 prefixos IPv4 + 7 IPv6).
            // ATENCAO: a Cloudflare pode ampliar a lista; revisar periodicamente
            // ou buscar de https://www.cloudflare.com/ips-v4 e /ips-v6.
            KnownIPNetworks =
            {
                // IPv4
                System.Net.IPNetwork.Parse("173.245.48.0/20"),
                System.Net.IPNetwork.Parse("103.21.244.0/22"),
                System.Net.IPNetwork.Parse("103.22.200.0/22"),
                System.Net.IPNetwork.Parse("103.31.4.0/22"),
                System.Net.IPNetwork.Parse("141.101.64.0/18"),
                System.Net.IPNetwork.Parse("108.162.192.0/18"),
                System.Net.IPNetwork.Parse("190.93.240.0/20"),
                System.Net.IPNetwork.Parse("188.114.96.0/20"),
                System.Net.IPNetwork.Parse("197.234.240.0/22"),
                System.Net.IPNetwork.Parse("198.41.128.0/17"),
                System.Net.IPNetwork.Parse("162.158.0.0/15"),
                System.Net.IPNetwork.Parse("104.16.0.0/13"),
                System.Net.IPNetwork.Parse("104.24.0.0/14"),
                System.Net.IPNetwork.Parse("172.64.0.0/13"),
                System.Net.IPNetwork.Parse("131.0.72.0/22"),
                // IPv6
                System.Net.IPNetwork.Parse("2400:cb00::/32"),
                System.Net.IPNetwork.Parse("2606:4700::/32"),
                System.Net.IPNetwork.Parse("2803:f800::/32"),
                System.Net.IPNetwork.Parse("2405:b500::/32"),
                System.Net.IPNetwork.Parse("2405:8100::/32"),
                System.Net.IPNetwork.Parse("2a06:98c0::/29"),
                System.Net.IPNetwork.Parse("2c0f:f248::/32"),
            },
        });

        // Tratamento global de erros — deve ser o primeiro middleware.
        app.UseExceptionHandler();
        app.UseStatusCodePages();

        if (app.Environment.IsDevelopment())
        {
            // OpenAPI JSON: GET /openapi/v1.json
            app.MapOpenApi();

            // Scalar UI: GET /scalar/v1
            app.MapScalarApiReference(options =>
            {
                options.Title = "LicenciamentoSoftware API";
                options.Theme = ScalarTheme.Purple;
            });
        }

        // HTTPS redirect — desabilitado em desenvolvimento para permitir HTTP do celular Android
        if (!app.Environment.IsDevelopment())
            app.UseHttpsRedirection();

        // Arquivos estáticos (wwwroot) — serve /.well-known/security.txt (RFC 9116).
        app.UseStaticFiles();

        // CORS — antes de Authentication para que preflight OPTIONS seja respondido corretamente
        app.UseCors("BffPolicy");

        // Rate limiting — antes de Authentication para rejeitar cedo
        app.UseRateLimiter();

        // Ordem obrigatória: Authentication antes de Authorization
        app.UseAuthentication();
        app.UseAuthorization();

        // Anti-replay aplicado apenas nos endpoints de validação de licença
        app.UseWhen(
            ctx => ctx.Request.Path.StartsWithSegments("/api/validacao"),
            branch => branch.UseMiddleware<AntiReplayMiddleware>());

        app.MapControllers();

        // Health check acessível em /health — somente GET. Sem a restrição,
        // MapHealthChecks responde 200 Healthy para qualquer método (POST/PUT/DELETE).
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            ResultStatusCodes =
            {
                [HealthStatus.Healthy]   = StatusCodes.Status200OK,
                [HealthStatus.Degraded]  = StatusCodes.Status200OK,
                [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
            },
        })
        .WithMetadata(new HttpMethodMetadata(new[] { HttpMethods.Get }));

        // Dashboard Hangfire — protegido por Basic Auth.
        // A senha é obrigatória: string vazia conta como ausente e a startup falha,
        // para nunca subir o dashboard com login admin sem senha (nem com "changeme").
        var hangfireUser     = app.Configuration["HangfireSettings:Usuario"];
        var hangfirePassword = app.Configuration["HangfireSettings:Senha"];

        if (string.IsNullOrWhiteSpace(hangfireUser) || string.IsNullOrWhiteSpace(hangfirePassword))
        {
            throw new InvalidOperationException(
                "HangfireSettings:Usuario e HangfireSettings:Senha devem estar configurados " +
                "(ex.: variaveis de ambiente HangfireSettings__Usuario / HangfireSettings__Senha). " +
                "O dashboard do Hangfire nao pode iniciar sem credenciais.");
        }

        app.UseHangfireDashboard("/hangfire", new DashboardOptions
        {
            Authorization = [new HangfireBasicAuthFilter(
                hangfireUser, hangfirePassword,
                app.Services.GetRequiredService<LoginAttemptTracker>())],
            DashboardTitle = "LicenseManager — Jobs",
            DisplayStorageConnectionString = false,
            AppPath = "/health",
        });

        // Registrar jobs recorrentes via cron
        var cfg = app.Configuration;

        RecurringJob.AddOrUpdate(
            "encerrar-sessoes-inativas",
            (EncerrarSessoesInativasJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronSessoesInativas"] ?? "*/5 * * * *");

        RecurringJob.AddOrUpdate(
            "expirar-licencas-periodo",
            (ExpirarLicencasPeriodoJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronExpiracaoLicencas"] ?? "0 * * * *");

        RecurringJob.AddOrUpdate(
            "renovar-licencas-automaticas",
            (RenovarLicencasAutomaticasJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronRenovacaoAutomatica"] ?? "15 * * * *");

        RecurringJob.AddOrUpdate(
            "rotacionar-tokens-licenca",
            (RotacionarTokensLicencaJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronRotacaoTokens"] ?? "0 2 * * *");

        RecurringJob.AddOrUpdate(
            "notificar-expiracao",
            (NotificarExpiracaoJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronNotificacao"] ?? "0 8 * * *");

        RecurringJob.AddOrUpdate(
            "excluir-empresas-encerradas",
            (ExcluirEmpresasEncerradasJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronExclusaoEmpresas"] ?? "0 3 * * *");

        // Fase 3, tarefa 3.1: geração automática do próximo
        // título, diária de madrugada em America/Sao_Paulo
        // (a data de referência do job é a desse fuso, E7).
        RecurringJob.AddOrUpdate(
            "gerar-titulos-automaticos",
            (GerarTitulosAutomaticosJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronGeracaoTitulos"] ?? "30 0 * * *",
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    "America/Sao_Paulo"),
            });

        // Fase 3, tarefa 3.2: detecção dos estágios 1 e 2,
        // diária de madrugada em America/Sao_Paulo, depois da
        // geração de títulos (ordem da spec 4.1: gera, depois
        // detecta transições e marcos).
        RecurringJob.AddOrUpdate(
            "detectar-estagios-automaticos",
            (DetectarEstagiosAutomaticosJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronDeteccaoEstagios"] ?? "45 0 * * *",
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    "America/Sao_Paulo"),
            });

        // Fase 4, tarefa 4.3: cobranças Pix diárias em
        // America/Sao_Paulo, depois da geração de
        // títulos (3.1) e antes dos avisos (3.3) — o
        // aviso do dia já leva o QR no PDF (G2).
        RecurringJob.AddOrUpdate(
            "criar-cobrancas-pix",
            (CriarCobrancasPixJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronCobrancasPix"] ?? "40 0 * * *",
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    "America/Sao_Paulo"),
            });

        // Fase 4, tarefa 4.6: conferência periódica
        // com o provedor, diária de madrugada em
        // America/Sao_Paulo, depois de títulos,
        // cobranças Pix e estágios e antes dos avisos
        // (3.3) — pagamento que o webhook perdeu baixa
        // antes de o aviso de cobrança do dia sair (G4).
        RecurringJob.AddOrUpdate(
            "conferir-cobrancas-provedor",
            (ConferirCobrancasProvedorJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronConferenciaProvedor"] ?? "50 0 * * *",
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    "America/Sao_Paulo"),
            });

        // Fase 5, tarefa 5.4: aplicação automática dos
        // estágios 3 (restrito) e 4 (suspenso) para todos,
        // sem interruptor do vendedor (H2), diária às
        // 00:55 em America/Sao_Paulo — depois da
        // conferência no provedor (00:50), para
        // pagamento que o webhook
        // perdeu baixar antes de qualquer suspensão, e
        // antes dos avisos (01:00), para o aviso do dia já
        // contar o estágio aplicado. Nunca antes do aviso
        // de tolerância tentado (tarefa 3.3) e nunca
        // cancela contrato (H5).
        RecurringJob.AddOrUpdate(
            "aplicar-estagios-automaticos",
            (AplicarEstagiosAutomaticosJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronAplicacaoEstagios"] ?? "55 0 * * *",
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    "America/Sao_Paulo"),
            });

        // Fase 3, tarefa 3.3: avisos automáticos de
        // cobrança nos marcos, diária de madrugada em
        // America/Sao_Paulo, depois da geração de títulos
        // e da detecção de estágios (ordem da spec 4.1:
        // gera, detecta transições e marcos, envia).
        RecurringJob.AddOrUpdate(
            "enviar-avisos-cobranca",
            (EnviarAvisosCobrancaJob job) => job.ExecuteAsync(CancellationToken.None),
            cfg["HangfireSettings:CronAvisosCobranca"] ?? "0 1 * * *",
            new RecurringJobOptions
            {
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    "America/Sao_Paulo"),
            });

        return app;
    }

    /// <summary>
    /// Aplica migrations pendentes do DbUp na inicialização da aplicação.
    /// Idempotente — scripts já aplicados são ignorados.
    /// </summary>
    internal static WebApplication UseDatabaseMigrations(this WebApplication app)
    {
        var migrator = app.Services.GetRequiredService<DatabaseMigrator>();
        migrator.MigrateUp();
        return app;
    }
}
