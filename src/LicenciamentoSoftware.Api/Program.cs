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

    // Fail-fast: segredo JWT ausente ou curto demais nao pode subir a API.
    // 32 caracteres = 256 bits, minimo para HMAC-SHA256.
    var jwtSecret = builder.Configuration["JwtSettings:Secret"];
    if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
    {
        throw new InvalidOperationException(
            "JwtSettings:Secret deve estar configurado com ao menos 32 caracteres " +
            "(variavel de ambiente JwtSettings__Secret).");
    }

    // --- Logging ---
    builder.Host.UseSerilog((context, services, configuration) =>
        configuration.ReadFrom.Configuration(context.Configuration)
                     .ReadFrom.Services(services)
                     .Enrich.FromLogContext()
                     .Enrich.WithMachineName()
                     .Enrich.WithEnvironmentName());

    // --- Serviços da API ---
    builder.Services.AddApiServices(builder.Configuration, builder.Environment);

    var app = builder.Build();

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
