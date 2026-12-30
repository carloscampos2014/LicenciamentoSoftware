using LicenciamentoSoftware.Api.Middleware;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Auth.Security;
using LicenciamentoSoftware.Application.Aplicacao.Abstractions;
using LicenciamentoSoftware.Application.Aplicacao.Handlers;
using LicenciamentoSoftware.Application.Auth.Handlers;
using LicenciamentoSoftware.Application.Cliente.Abstractions;using LicenciamentoSoftware.Application.Cliente.Handlers;
using LicenciamentoSoftware.Application.ClienteFinal.Abstractions;
using LicenciamentoSoftware.Application.ClienteFinal.Handlers;
using LicenciamentoSoftware.Application.Jobs;
using LicenciamentoSoftware.Application.Dashboard.Abstractions;
using LicenciamentoSoftware.Application.Dashboard.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Handlers;using LicenciamentoSoftware.Application.TipoLicenca.Abstractions;
using LicenciamentoSoftware.Application.TipoLicenca.Handlers;
using LicenciamentoSoftware.Application.Usuario.Abstractions;
using LicenciamentoSoftware.Application.Usuario.Handlers;
using LicenciamentoSoftware.Infrastructure.Email;
using LicenciamentoSoftware.Infrastructure.Identity;
using LicenciamentoSoftware.Infrastructure.Jobs;
using LicenciamentoSoftware.Infrastructure.Pdf;
using LicenciamentoSoftware.Infrastructure.ProvedorPix;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Hangfire;
using Hangfire.PostgreSql;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;

namespace LicenciamentoSoftware.Api.Configuration;

/// <summary>
/// Extensões de registro de serviços da API.
/// Mantém o Program.cs limpo — cada grupo de serviços tem seu próprio método.
/// </summary>
internal static class ServiceCollectionExtensions
{
    internal static IServiceCollection AddApiServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddControllers();
        services.AddOpenApi();
        services.AddHttpContextAccessor();

        // ProblemDetails + handler centralizado de exceções não tratadas.
        services.AddProblemDetails();
        services.AddExceptionHandler<GlobalExceptionHandler>();

        // Bloqueio após falhas repetidas de Basic Auth (dashboard do Hangfire).
        services.AddSingleton<LoginAttemptTracker>();

        services.AddApiAuthentication(configuration);
        services.AddApiAuthorization();
        services.AddApiCors(configuration);
        services.AddApiHealthChecks();
        services.AddApiRateLimiting(configuration);
        services.AddAntiReplayOptions(configuration);
        services.AddInfrastructureServices(configuration);
        services.AddApplicationHandlers();
        services.AddGestaoHandlers();
        services.AddJobServices(configuration);

        return services;
    }

    private static IServiceCollection AddApiAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var secret = configuration["JwtSettings:Secret"] ?? string.Empty;
        var emissor = configuration["JwtSettings:Emissor"] ?? "LicenciamentoSoftware";
        var audiencia = configuration["JwtSettings:Audiencia"] ?? "LicenciamentoSoftware";

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    // Lê o secret em tempo de validação via IssuerSigningKeyResolver
                    // para evitar falha na startup quando secret está vazio no appsettings base
                    IssuerSigningKeyResolver = (_, _, _, _) =>
                    {
                        var currentSecret = configuration["JwtSettings:Secret"] ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(currentSecret))
                            return [];
                        return [new SymmetricSecurityKey(Encoding.UTF8.GetBytes(currentSecret))];
                    },
                    ValidateIssuer = true,
                    ValidIssuer = emissor,
                    ValidateAudience = true,
                    ValidAudience = audiencia,
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.Zero,
                    // O papel vai no JWT como claim ClaimTypes.Role (JwtTokenService);
                    // fixar o tipo explicita que RequireRole() lê essa claim.
                    RoleClaimType = ClaimTypes.Role,
                };
            });

        return services;
    }

    private static IServiceCollection AddApiAuthorization(
        this IServiceCollection services)
    {
        services.AddAuthorization(options =>
        {
            // Hierarquia de papéis (o papel vem do banco — tabela usuario_papel —
            // e vai no JWT como claim ClaimTypes.Role; ver JwtTokenService).
            // AdministradorCliente > OperadorCliente > Leitor: cada policy aceita
            // o próprio papel e os superiores. AdministradorPlataforma é o papel
            // de super-admin do portal interno (previsto em CriarUsuarioValidator)
            // e passa em todas as policies.
            //
            // Tokens temporários ("Desafio2FA" e "DefinirSenha") NÃO são sessões:
            // são rejeitados em todas as policies (não estão em nenhuma lista de
            // papéis) e também na DefaultPolicy (endpoints [Authorize] sem policy),
            // via RequireAssertion abaixo. Antes desta correção, um token de desafio
            // de 60 min passava em qualquer endpoint autenticado.
            // O JWT carrega ClaimTypes.Role e o JwtBearer pode expô-lo como
            // "role" ou como a URI longa — por isso os dois tipos são checados.
            var policyAutenticado = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .RequireAssertion(ctx =>
                {
                    var papeis = ctx.User.FindAll("role").Select(c => c.Value)
                        .Concat(ctx.User.FindAll(System.Security.Claims.ClaimTypes.Role)
                            .Select(c => c.Value));
                    return !papeis.Any(p => p is "Desafio2FA" or "DefinirSenha");
                })
                .Build();

            options.DefaultPolicy = policyAutenticado;
            options.AddPolicy("AdministradorCliente", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole("AdministradorCliente", "AdministradorPlataforma"));

            options.AddPolicy("OperadorCliente", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole("AdministradorCliente", "OperadorCliente", "AdministradorPlataforma"));

            options.AddPolicy("Leitor", policy => policy
                .RequireAuthenticatedUser()
                .RequireRole("AdministradorCliente", "OperadorCliente", "Leitor", "AdministradorPlataforma"));
        });

        return services;
    }

    private static IServiceCollection AddInfrastructureServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // DbConnectionFactory — usa IConfiguration para ler a connection string em tempo de uso
        // Necessário para suportar injeção de config em testes sem registrar a string no startup
        services.AddSingleton<DbConnectionFactory>(sp =>
        {
            var cs = sp.GetRequiredService<IConfiguration>()
                .GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection não configurado.");
            return new DbConnectionFactory(cs);
        });

        // UnitOfWork scoped — uma transação por request
        services.AddScoped<IUnitOfWork, UnitOfWork>();

        // Repositórios
        services.AddScoped<IUsuarioRepository, UsuarioRepository>();
        services.AddScoped<IRefreshTokenRepository, RefreshTokenRepository>();
        services.AddScoped<ILicencaRepository, LicencaRepository>();
        services.AddScoped<ILicencaTokenRepository, LicencaTokenRepository>();
        services.AddScoped<INonceRepository, NonceRepository>();
        // Fase 5 — repositórios de gestão
        services.AddScoped<IClienteRepository, ClienteRepository>();
        services.AddScoped<IUsuarioGestaoRepository, UsuarioGestaoRepository>();
        services.AddScoped<IClienteFinalRepository, ClienteFinalRepository>();
        services.AddScoped<IContratoRepository, ContratoRepository>();
        services.AddScoped<IAplicacaoRepository, AplicacaoRepository>();
        services.AddScoped<ITipoLicencaRepository, TipoLicencaRepository>();
        // Fase 6 — repositórios de licença
        services.AddScoped<ILicencaGestaoRepository, LicencaGestaoRepository>();
        services.AddScoped<ILicencaSessaoRepository, LicencaSessaoRepository>();
        services.AddScoped<ILicencaInstalacaoRepository, LicencaInstalacaoRepository>();
        // Fase 7 — repositório de validação
        services.AddScoped<IValidacaoLicencaRepository, ValidacaoLicencaRepository>();

        // Fase 9.1 — repositório de log de validação
        services.AddScoped<IValidacaoLogRepository, ValidacaoLogRepository>();

        // Fase 9.1 — repositório do dashboard
        services.AddScoped<IDashboardRepository, DashboardRepository>();

        // Auditoria
        services.AddScoped<IAuditLogWriter, AuditLogWriter>();

        // Segurança
        services.AddScoped<IPasswordHasher, PasswordHasher>();
        services.AddSingleton<IJwtTokenService, JwtTokenService>();
        services.AddSingleton<ITotpService, TotpService>();
        services.AddSingleton<IHmacLicencaTokenService, HmacLicencaTokenService>();
        services.AddSingleton<IClock, SystemClock>();
        // Lockout progressivo de login/TOTP (achado 6) — em memória, por instância.
        services.AddSingleton<ILoginAttemptTracker, InMemoryLoginAttemptTracker>();

        // Data Protection — protege os segredos TOTP persistidos (achado 2).
        // O key ring é persistido em DataProtection:KeysPath (env var
        // DataProtection__KeysPath) quando configurado, num volume persistente
        // COM BACKUP: sem as chaves, todos os segredos cifrados ficam ilegíveis
        // e o 2FA trava até reset pelo admin. Sem o caminho configurado, usa
        // o default do ASP.NET Core (mantém os testes de integração sem diretório).
        var dataProtection = services.AddDataProtection()
            .SetApplicationName("LicenciamentoSoftware");
        var caminhoChaves = configuration["DataProtection:KeysPath"];
        if (!string.IsNullOrWhiteSpace(caminhoChaves))
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(caminhoChaves));

        services.AddSingleton<IProtetorSegredoTotp, TotpSecretProtector>();
        // Fase 4, tarefa 4.2: credencial do provedor Pix
        // do vendedor, finalidade própria (G3).
        services.AddSingleton<IProtetorCredencialProvedor,
            CredencialProvedorProtector>();

        // ICurrentUser — lê claims do HttpContext
        services.AddScoped<ICurrentUser, CurrentUser>();

        // DatabaseMigrator — também lazy via IConfiguration
        services.AddSingleton<DatabaseMigrator>(sp =>
        {
            var cs = sp.GetRequiredService<IConfiguration>()
                .GetConnectionString("DefaultConnection")
                ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection não configurado.");
            return new DatabaseMigrator(cs);
        });

        return services;
    }

    private static IServiceCollection AddApplicationHandlers(
        this IServiceCollection services)
    {
        services.AddScoped<LoginHandler>();
        services.AddScoped<VerificarTotpHandler>();
        services.AddScoped<RefreshTokenHandler>();
        services.AddScoped<LogoutHandler>();
        services.AddScoped<ConfigurarTotpHandler>();
        services.AddScoped<ConfirmarTotpHandler>();
        services.AddScoped<DesativarTotpHandler>();
        services.AddScoped<AutoCadastrarClienteHandler>();
        services.AddScoped<DefinirSenhaInicialHandler>();

        // Fase 17 — Segurança de conta
        services.AddScoped<IRecuperacaoSenhaRepository, RecuperacaoSenhaRepository>();
        services.AddScoped<ISolicitacaoReset2FARepository, SolicitacaoReset2FARepository>();
        services.AddScoped<AlterarSenhaHandler>();
        services.AddScoped<EsqueciSenhaHandler>(sp =>
        {
            var config    = sp.GetRequiredService<IConfiguration>();
            var portalUrl = config["AppSettings:PortalUrl"] ?? "https://licensemanager.enzojb.com.br";
            return new EsqueciSenhaHandler(
                sp.GetRequiredService<IUsuarioRepository>(),
                sp.GetRequiredService<IRecuperacaoSenhaRepository>(),
                sp.GetRequiredService<IEmailService>(),
                sp.GetRequiredService<IEmailTemplateRenderer>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<IUnitOfWork>(),
                portalUrl);
        });
        services.AddScoped<RedefinirSenhaHandler>();
        services.AddScoped<SolicitarReset2FAHandler>(sp =>
        {
            var config    = sp.GetRequiredService<IConfiguration>();
            var portalUrl = config["AppSettings:PortalUrl"] ?? "https://licensemanager.enzojb.com.br";
            return new SolicitarReset2FAHandler(
                sp.GetRequiredService<IJwtTokenService>(),
                sp.GetRequiredService<IUsuarioRepository>(),
                sp.GetRequiredService<IPasswordHasher>(),
                sp.GetRequiredService<ISolicitacaoReset2FARepository>(),
                sp.GetRequiredService<IEmailService>(),
                sp.GetRequiredService<IEmailTemplateRenderer>(),
                sp.GetRequiredService<IClock>(),
                portalUrl);
        });
        services.AddScoped<ConfirmarReset2FAHandler>();
        services.AddScoped<AprovarReset2FAHandler>();

        // Handlers Fase 4 — resolve defaultExpiracaoMinutos a partir de IConfiguration
        services.AddScoped<EmitirTokenLicencaHandler>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var expiracaoMinutos = int.TryParse(
                config["LicencaTokenSettings:DefaultExpiracaoMinutos"], out var min) ? min : 525600;
            return new EmitirTokenLicencaHandler(
                sp.GetRequiredService<ILicencaRepository>(),
                sp.GetRequiredService<ILicencaTokenRepository>(),
                sp.GetRequiredService<IHmacLicencaTokenService>(),
                sp.GetRequiredService<IUnitOfWork>(),
                expiracaoMinutos);
        });

        services.AddScoped<RenovarTokenLicencaHandler>(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var expiracaoMinutos = int.TryParse(
                config["LicencaTokenSettings:DefaultExpiracaoMinutos"], out var min) ? min : 525600;
            return new RenovarTokenLicencaHandler(
                sp.GetRequiredService<ILicencaRepository>(),
                sp.GetRequiredService<ILicencaTokenRepository>(),
                sp.GetRequiredService<IHmacLicencaTokenService>(),
                sp.GetRequiredService<IUnitOfWork>(),
                expiracaoMinutos);
        });

        return services;
    }

    private static IServiceCollection AddGestaoHandlers(
        this IServiceCollection services)
    {
        // Cliente
        services.AddScoped<CriarClienteHandler>();
        services.AddScoped<AtualizarClienteHandler>();
        services.AddScoped<DesativarClienteHandler>();
        services.AddScoped<BuscarClientePorIdHandler>();
        services.AddScoped<ListarClientesHandler>();
        services.AddScoped<EncerrarContaEmpresaHandler>();
        // Usuario
        services.AddScoped<CriarUsuarioHandler>();
        services.AddScoped<AtualizarUsuarioHandler>();
        services.AddScoped<DesativarUsuarioHandler>();
        services.AddScoped<BuscarUsuarioPorIdHandler>();
        services.AddScoped<ListarUsuariosHandler>();
        services.AddScoped<ExcluirContaHandler>();
        // ClienteFinal
        services.AddScoped<CriarClienteFinalHandler>();
        services.AddScoped<AtualizarClienteFinalHandler>();
        services.AddScoped<DesativarClienteFinalHandler>();
        services.AddScoped<BuscarClienteFinalPorIdHandler>();
        services.AddScoped<ListarClientesFinaisHandler>();
        // Financeiro (Fase 1, tarefas 1.1 a 1.6)
        services.AddScoped<ObterStatusFinanceiroHandler>();
        services.AddScoped<ListarLicencasDisponiveisHandler>();
        services.AddScoped<ListarContratosHandler>();
        services.AddScoped<CriarContratoHandler>();
        services.AddScoped<BuscarContratoPorIdHandler>();
        services.AddScoped<ListarTrilhaContratoHandler>();
        services.AddScoped<GerarProximoTituloHandler>();
        services.AddScoped<ListarTitulosHandler>();
        services.AddScoped<ListarTitulosContratoHandler>();
        services.AddScoped<RegistrarBaixaHandler>();
        services.AddScoped<EstornarBaixaHandler>();
        services.AddScoped<ListarBaixasTituloHandler>();
        services.AddScoped<AlterarQuantidadeHandler>();
        services.AddScoped<ObterResumoFinanceiroHandler>();
        services.AddScoped<ObterReceitaPrevistaHandler>();
        services.AddScoped<ObterCarteiraVencidaHandler>();
        services.AddScoped<ObterTaxaRecuperacaoHandler>();
        services.AddScoped<ObterReguaContratoHandler>();
        services.AddScoped<ListarInadimplenciaHandler>();
        services.AddScoped<ListarSugestoesCancelamentoHandler>();
        services.AddScoped<ListarElegiveisMigracaoHandler>();
        services.AddScoped<AplicarMigracaoPeriodicidadeHandler>();
        services.AddScoped<CancelarMigracaoPendenteHandler>();
        services.AddScoped<ConfirmarEstagioHandler>();
        services.AddScoped<ReverterConfirmacaoHandler>();
        services.AddScoped<RenegociarTituloHandler>();
        services.AddScoped<AtualizarAvisosClienteFinalHandler>();
        // Fase 3, tarefa 3.4: faturas a partir do título
        // (listar/detalhar e emissão sob demanda de título
        // antigo; a emissão junto com o título é do
        // repositório, na transação da geração).
        services.AddScoped<ListarFaturasHandler>();
        services.AddScoped<BuscarFaturaHandler>();
        services.AddScoped<EmitirFaturaTituloHandler>();
        // Fase 3, tarefa 3.5: entrega da fatura em PDF
        // (anexo do aviso, download e reenvio manual),
        // gerado na hora sem arquivo guardado (F4/F6).
        services.AddSingleton<IGeradorFaturaPdf,
            PdfSharpFaturaPdfGerador>();
        // Fase 4, tarefa 4.1: camada de integração com
        // o provedor Pix (Mercado Pago, API de Orders).
        // A credencial é do vendedor e entra por chamada
        // (cadastro criptografado é a 4.2); aqui só o
        // cliente HTTP tipado com o endereço da API.
        services.AddHttpClient<IProvedorPix,
            MercadoPagoProvedorPix>(cliente =>
            {
                cliente.BaseAddress = new Uri(
                    "https://api.mercadopago.com/");
            });
        services.AddScoped<BaixarFaturaPdfHandler>();
        services.AddScoped<ReenviarFaturaEmailHandler>();
        // Fase 3, tarefa 3.6: referência do documento
        // fiscal do vendedor na fatura (tipo + número),
        // único campo editável depois da emissão.
        services.AddScoped<
            RegistrarReferenciaFiscalFaturaHandler>();
        // Fase 4, tarefa 4.2: credenciais do provedor
        // Pix por vendedor/ambiente (G3/G7), tela só do
        // AdministradorCliente.
        services.AddScoped<ICredencialProvedorRepository,
            CredencialProvedorRepository>();
        services.AddScoped<ObterProvedorPixHandler>();
        services.AddScoped<SalvarCredencialProvedorHandler>();
        services.AddScoped<RemoverCredencialProvedorHandler>();
        services.AddScoped<TestarCredencialProvedorHandler>();
        services.AddScoped<TrocarAmbienteProvedorHandler>();
        // Fase 4, tarefa 4.3: cobrança Pix ao gerar a
        // fatura (G1/G2/G7) — passo separado e
        // repetível, com unidade de trabalho nova por
        // gravação (linha pendente, conclusão, trilha).
        services.AddScoped<ICobrancaPixRepository,
            CobrancaPixRepository>();
        // Fase 4, tarefa 4.4: webhook do provedor
        // (G4) — endpoint público autenticado por
        // assinatura, evento registrado sem duplicar.
        // Tarefa 4.5: a conciliação decide baixa
        // automática (G5), reversão de estorno (G6) e
        // fila de divergências na mesma transação do
        // evento; a conferência periódica (4.6) chama
        // a mesma rotina.
        services.AddScoped<IEventoProvedorRepository,
            EventoProvedorRepository>();
        services.AddScoped<IConciliacaoPixRepository,
            ConciliacaoPixRepository>();
        services.AddScoped<IConciliacaoPixService,
            ConciliacaoPixService>();
        services.AddScoped<IWebhookProvedorService>(sp =>
            new WebhookProvedorService(
                sp.GetRequiredService<IContratoRepository>(),
                sp.GetRequiredService<ICredencialProvedorRepository>(),
                sp.GetRequiredService<IEventoProvedorRepository>(),
                sp.GetRequiredService<IProtetorCredencialProvedor>(),
                sp.GetRequiredService<IProvedorPix>(),
                sp.GetRequiredService<IConciliacaoPixService>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WebhookProvedorService>>()));
        // Fase 4, tarefa 4.6: conferência periódica
        // com o provedor (G4) — reserva do webhook e
        // botão "consultar agora", mesma rotina de
        // conciliação da 4.5, unidade de trabalho nova
        // por cobrança consultada.
        // Fase 4, tarefa 4.7: tela de conciliação
        // manual (G5/G6, ponto A6) — fila com ações e
        // trilha, crédito que abate o próximo título
        // na geração (manual e automática).
        services.AddScoped<IFilaConciliacaoRepository,
            FilaConciliacaoRepository>();
        services.AddScoped<ListarConciliacaoHandler>();
        services.AddScoped<ResolverConciliacaoHandler>();
        services.AddScoped<ConferenciaProvedorService>(sp =>
            new ConferenciaProvedorService(
                sp.GetRequiredService<IContratoRepository>(),
                sp.GetRequiredService<ICredencialProvedorRepository>(),
                sp.GetRequiredService<ICobrancaPixRepository>(),
                sp.GetRequiredService<IEventoProvedorRepository>(),
                sp.GetRequiredService<IProtetorCredencialProvedor>(),
                sp.GetRequiredService<IProvedorPix>(),
                sp.GetRequiredService<IConciliacaoPixService>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ConferenciaProvedorService>>()));
        services.AddScoped<CobrancaPixService>(sp =>
            new CobrancaPixService(
                sp.GetRequiredService<IContratoRepository>(),
                sp.GetRequiredService<ICredencialProvedorRepository>(),
                sp.GetRequiredService<ICobrancaPixRepository>(),
                sp.GetRequiredService<IProtetorCredencialProvedor>(),
                sp.GetRequiredService<IProvedorPix>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<CobrancaPixService>>()));
        // Fase 3, tarefa 3.1: geração automática do próximo
        // título. Unidade de trabalho nova por contrato, para
        // cada um gravar (ou falhar) isolado no lote do job.
        services.AddScoped<GeracaoAutomaticaTitulosService>(sp =>
            new GeracaoAutomaticaTitulosService(
                sp.GetRequiredService<IContratoRepository>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<GeracaoAutomaticaTitulosService>>(),
                fila: sp.GetRequiredService<IFilaConciliacaoRepository>()));
        // Fase 3, tarefa 3.2: detecção automática dos estágios
        // 1 e 2. Unidade de trabalho nova por contrato, igual
        // à geração de títulos.
        services.AddScoped<DeteccaoEstagiosAutomaticosService>(sp =>
            new DeteccaoEstagiosAutomaticosService(
                sp.GetRequiredService<IContratoRepository>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DeteccaoEstagiosAutomaticosService>>()));
        // Fase 5, tarefa 5.4: aplicação automática dos
        // estágios 3 e 4 para todos, sem interruptor do
        // vendedor (H2). Unidade de trabalho nova por
        // contrato, igual à detecção.
        services.AddScoped<AplicacaoEstagiosAutomaticosService>(sp =>
            new AplicacaoEstagiosAutomaticosService(
                sp.GetRequiredService<IContratoRepository>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AplicacaoEstagiosAutomaticosService>>()));
        // Fase 3, tarefa 3.3: avisos automáticos de
        // cobrança nos marcos. Unidade de trabalho nova
        // por aviso, e-mail da plataforma (F3).
        services.AddScoped<AvisosCobrancaService>(sp =>
            new AvisosCobrancaService(
                sp.GetRequiredService<IContratoRepository>(),
                sp.GetRequiredService<IEmailService>(),
                sp.GetRequiredService<IGeradorFaturaPdf>(),
                () => new UnitOfWork(
                    sp.GetRequiredService<DbConnectionFactory>()),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<AvisosCobrancaService>>(),
                cobrancasPix: sp.GetRequiredService<CobrancaPixService>()));
        // Aplicacao
        services.AddScoped<CriarAplicacaoHandler>();
        services.AddScoped<AtualizarAplicacaoHandler>();
        services.AddScoped<DesativarAplicacaoHandler>();
        services.AddScoped<BuscarAplicacaoPorIdHandler>();
        services.AddScoped<ListarAplicacoesHandler>();
        // TipoLicenca
        services.AddScoped<ListarTiposLicencaHandler>();
        services.AddScoped<BuscarTipoLicencaPorIdHandler>();

        // Fase 6 — handlers de licença
        services.AddScoped<EmitirLicencaHandler>();
        services.AddScoped<BuscarLicencaPorIdHandler>();
        services.AddScoped<ListarLicencasHandler>();
        services.AddScoped<DesativarLicencaHandler>();
        services.AddScoped<RenovarPeriodoHandler>();
        services.AddScoped<EncerrarSessaoHandler>();
        services.AddScoped<LiberarInstalacaoHandler>();

        // Issue #219 — edição de detalhes
        services.AddScoped<EditarDetalhesUsuariosHandler>();
        services.AddScoped<EditarDetalhesInstalacaoHandler>();
        services.AddScoped<EditarRenovacaoAutomaticaHandler>();

        // Fase 9.1 — handlers do dashboard
        services.AddScoped<BuscarDashboardResumoHandler>();
        services.AddScoped<BuscarDashboardAlertasHandler>();

        // Fase 7 — handlers de validação
        services.AddScoped<ValidarLoginHandler>();
        services.AddScoped<HeartbeatHandler>();
        services.AddScoped<LogoutValidacaoHandler>();
        services.AddScoped<ValidarInstalacaoHandler>();
        return services;
    }

    private static IServiceCollection AddApiCors(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Achado 5: sem lista de origens, o fallback antigo liberava qualquer origem
        // COM credenciais (AllowCredentials + SetIsOriginAllowed(_ => true)).
        // Fora de Development a API nao sobe sem origens explicitas — a validacao
        // fail-fast fica em Program.cs, APOS Build() (ver comentario la).
        // As origens sao lidas de forma preguicosa, dentro do AddPolicy: a
        // configuracao injetada por WebApplicationFactory nos testes
        // (ConfigureAppConfiguration) so e mesclada a configuracao final no
        // Build(); ler builder.Configuration aqui, no registro, nao a enxergaria
        // e derrubava todos os testes de integracao. O AddPolicy so executa
        // quando a politica e resolvida (apos o Build), entao enxerga a
        // configuracao final — em producao as origens do appsettings/env, nos
        // testes as origens injetadas pela factory.
        services.AddCors(options =>
        {
            // Política para o BFF (Web.Server) — permite cookies e JWT
            options.AddPolicy("BffPolicy", policy =>
            {
                var origensPermitidas = configuration
                    .GetSection("Cors:AllowedOrigins")
                    .Get<string[]>() ?? [];

                if (origensPermitidas.Length > 0)
                    policy.WithOrigins(origensPermitidas);
                else
                    policy.SetIsOriginAllowed(_ => true); // só Development — ver Program.cs

                policy.AllowAnyHeader()
                      .AllowAnyMethod()
                      .AllowCredentials(); // necessário para cookies HttpOnly via BFF
            });
        });

        return services;
    }

    private static IServiceCollection AddApiRateLimiting(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var requisicoesPorMinuto = int.TryParse(
            configuration["RateLimiting:ValidacaoRequisicoesPorMinuto"], out var rpm) ? rpm : 60;

        services.AddRateLimiter(options =>
        {
            // Achado 12: o limite antigo era global (um único balde para todos os
            // clientes). Todas as policies abaixo são particionadas por IP do cliente
            // (CF-Connecting-IP → X-Forwarded-For → RemoteIpAddress).
            //
            // Achado 6: os limites por IP dos endpoints de auth são deliberadamente
            // generosos — o BFF chama a API pela URL pública e todo o tráfego do
            // portal chega com um único IP de egresso (ver ClientIpResolver).
            // A defesa real contra brute force é o lockout progressivo por conta
            // (ILoginAttemptTracker) dentro de LoginHandler/VerificarTotpHandler.

            // Política para endpoints de validação de licença — sliding window por IP
            options.AddPolicy("validacao", context =>
                RateLimitPartition.GetSlidingWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = requisicoesPorMinuto,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 6, // janelas de 10 segundos
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            // Login por senha — flood protection por IP; brute force por conta
            // é barrado pelo lockout em LoginHandler (5 falhas/10 min).
            options.AddPolicy("login", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            // Verificação TOTP (6 dígitos) — flood protection por IP; brute force
            // por usuário é barrado pelo lockout em VerificarTotpHandler.
            options.AddPolicy("totp", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 30,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            // Refresh de token — generoso: o BFF renova automaticamente em 401
            // e o refresh token (64 bytes aleatórios) não é brute-forçável.
            options.AddPolicy("refresh", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 60,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            // Auto-cadastro público (criação de tenant + admin) — anti-abuso.
            options.AddPolicy("cadastro", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            // Recuperação de senha e reset de 2FA — anti-spam de e-mail e
            // anti-enumeração por força bruta de token.
            options.AddPolicy("recuperacao-senha", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 5,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            // Webhook do provedor Pix (tarefa 4.4) —
            // endpoint público: teto generoso por IP
            // para a rajada/reentrega legítima do
            // provedor, sem deixar flood de assinatura
            // forjada martelar banco e consulta.
            options.AddPolicy("webhook-provedor", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: ClientIpResolver.ObterIp(context),
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = 120,
                        Window = TimeSpan.FromMinutes(1),
                        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        QueueLimit = 0,
                    }));

            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                return ValueTask.CompletedTask;
            };
        });

        return services;
    }

    private static IServiceCollection AddAntiReplayOptions(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.Configure<AntiReplayOptions>(opts =>
        {
            opts.JanelaMinutos = int.TryParse(
                configuration["LicencaTokenSettings:AntiReplayJanelaMinutos"], out var min) ? min : 5;
        });

        return services;
    }

    private static IServiceCollection AddApiHealthChecks(
        this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy("API operacional"));

        return services;
    }

    private static IServiceCollection AddJobServices(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Configurações de jobs e e-mail
        services.Configure<JobSettings>(configuration.GetSection("JobSettings"));
        services.Configure<EmailSettings>(configuration.GetSection("EmailSettings"));

        // Serviços de e-mail
        services.AddSingleton<IEmailTemplateRenderer, TemplateRenderer>();
        services.AddScoped<IEmailService, SmtpEmailService>();

        // Jobs — scoped para que repositórios sejam resolvidos por escopo de execução
        var jobSettings = configuration.GetSection("JobSettings").Get<JobSettings>() ?? new JobSettings();

        services.AddScoped<EncerrarSessoesInativasJob>(sp =>
            new EncerrarSessoesInativasJob(
                sp.GetRequiredService<ILicencaSessaoRepository>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<EncerrarSessoesInativasJob>>(),
                jobSettings.SessoesInativasLimiteHoras));

        services.AddScoped<ExpirarLicencasPeriodoJob>(sp =>
            new ExpirarLicencasPeriodoJob(
                sp.GetRequiredService<ILicencaGestaoRepository>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ExpirarLicencasPeriodoJob>>()));

        services.AddScoped<RenovarLicencasAutomaticasJob>(sp =>
            new RenovarLicencasAutomaticasJob(
                sp.GetRequiredService<ILicencaGestaoRepository>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RenovarLicencasAutomaticasJob>>(),
                jobSettings.DiasAntecedenciaNotificacao));

        services.AddScoped<RotacionarTokensLicencaJob>(sp =>
            new RotacionarTokensLicencaJob(
                sp.GetRequiredService<ILicencaTokenRepository>(),
                sp.GetRequiredService<RenovarTokenLicencaHandler>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<RotacionarTokensLicencaJob>>(),
                jobSettings.DiasAntecedenciaNotificacao));

        services.AddScoped<NotificarExpiracaoJob>(sp =>
            new NotificarExpiracaoJob(
                sp.GetRequiredService<ILicencaGestaoRepository>(),
                sp.GetRequiredService<ILicencaTokenRepository>(),
                sp.GetRequiredService<IUsuarioRepository>(),
                sp.GetRequiredService<IEmailService>(),
                sp.GetRequiredService<IEmailTemplateRenderer>(),
                sp.GetRequiredService<IClock>(),
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<NotificarExpiracaoJob>>(),
                jobSettings.DiasAntecedenciaNotificacao));

        // Fase 12.1 — job de exclusão física de empresas encerradas
        services.AddScoped<ExcluirEmpresasEncerradasJob>();

        // Fase 3, tarefa 3.1 — job diário que gera o título do
        // próximo período de todos os contratos do módulo
        // financeiro (F1: sem interruptor do vendedor).
        services.AddScoped<GerarTitulosAutomaticosJob>();
        // Fase 3, tarefa 3.2 — job diário que detecta a
        // transição para vencido/tolerância de todos os
        // contratos do módulo (F1/F7: sem confirmação).
        services.AddScoped<DetectarEstagiosAutomaticosJob>();
        // Fase 5, tarefa 5.4 — job diário das 00:55 que
        // aplica restrito/suspenso de todos os contratos do
        // módulo (H2: sem interruptor, sem confirmação;
        // cancelamento nunca automático).
        services.AddScoped<AplicarEstagiosAutomaticosJob>();
        // Fase 3, tarefa 3.3 — job diário dos avisos
        // automáticos de cobrança nos marcos (F1/F3/F7).
        services.AddScoped<EnviarAvisosCobrancaJob>();
        // Fase 4, tarefa 4.3 — job diário das cobranças
        // Pix: cria a que falta, tenta de novo a que
        // falhou e expira/cancela a pendente (G1/G2).
        services.AddScoped<CriarCobrancasPixJob>();
        // Fase 4, tarefa 4.6 — job diário da
        // conferência com o provedor (G4: reserva do
        // webhook, sem interruptor do vendedor).
        services.AddScoped<ConferirCobrancasProvedorJob>();

        // Hangfire — storage PostgreSQL (mesma connection string da app)
        var connectionString = configuration.GetConnectionString("DefaultConnection")!;
        services.AddHangfire(cfg => cfg
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString)));

        // Servidor Hangfire — processa jobs em background
        services.AddHangfireServer(o =>
        {
            o.WorkerCount = 2;
            o.Queues = ["default"];
        });

        return services;
    }
}
