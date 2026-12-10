using LicenciamentoSoftware.Api.Configuration;
using Serilog;

// Configura Serilog antes de qualquer coisa para capturar erros de startup.
Log.Logger = new LoggerConfiguration()
    .WriteTo.Console(formatProvider: System.Globalization.CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    Log.Information("Iniciando LicenciamentoSoftware.Api");

    var builder = WebApplication.CreateBuilder(args);

    // --- Logging ---
    builder.Host.UseSerilog((context, services, configuration) =>
        configuration.ReadFrom.Configuration(context.Configuration)
                     .ReadFrom.Services(services)
                     .Enrich.FromLogContext()
                     .Enrich.WithMachineName()
                     .Enrich.WithEnvironmentName());

    // --- Serviços da API ---
    builder.Services.AddApiServices(builder.Configuration);

    var app = builder.Build();

    // Fail-fast: segredo JWT ausente ou curto demais nao pode subir a API.
    // 32 caracteres = 256 bits, minimo para HMAC-SHA256.
    // A validacao fica APOS Build() (e nao antes): configuracao injetada por
    // WebApplicationFactory nos testes (ConfigureAppConfiguration) so e
    // mesclada a configuracao final no Build(); ler builder.Configuration
    // antes disso nao enxerga os valores de teste e derrubava todos os
    // testes de integracao (entry point saia sem construir o IHost).
    // Em producao o comportamento e o mesmo: a API nao sobe sem segredo valido.
    var jwtSecret = app.Configuration["JwtSettings:Secret"];
    if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
    {
        throw new InvalidOperationException(
            "JwtSettings:Secret deve estar configurado com ao menos 32 caracteres " +
            "(variavel de ambiente JwtSettings__Secret).");
    }

    // Fail-fast (achado 5): sem lista de origens, o fallback antigo liberava
    // qualquer origem COM credenciais. Fora de Development a API nao sobe sem
    // origens explicitas — falhar na startup e melhor que servir CORS aberto
    // por engano. Em Development o fallback permissivo permanece (front-ends
    // locais em portas variadas).
    // A validacao fica APOS Build() pelo mesmo motivo do JWT acima: a
    // configuracao injetada por WebApplicationFactory nos testes so e mesclada
    // a configuracao final no Build().
    var origensCors = app.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (origensCors.Length == 0 && !app.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "Cors:AllowedOrigins está vazio. Configure as origens permitidas " +
            "(ex.: https://licensemanager.enzojb.com.br) antes de subir a API " +
            "fora de Development.");
    }

    // --- Pipeline HTTP ---
    app.UseDatabaseMigrations();
    app.UseApiPipeline();

    app.Run();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "API encerrada inesperadamente");
}
finally
{
    Log.CloseAndFlush();
}

// Necessário para WebApplicationFactory nos testes de integração.
public partial class Program { }
