using LicenciamentoSoftware.Application.Abstractions;

namespace LicenciamentoSoftware.Application.Auth.Handlers;

/// <summary>
/// Inicia o fluxo de recuperação de senha por e-mail.
/// Gera um token seguro, armazena o hash e envia o link por e-mail.
/// Sempre retorna sucesso (mesmo se e-mail não existir) para não vazar informações.
/// Um novo pedido invalida os links pendentes anteriores e respeita um
/// cooldown por conta, para não virar ferramenta de spam de e-mail.
/// </summary>
public sealed class EsqueciSenhaHandler
{
    private readonly IUsuarioRepository _usuarioRepository;
    private readonly IRecuperacaoSenhaRepository _recuperacaoRepo;
    private readonly IEmailService _emailService;
    private readonly IEmailTemplateRenderer _renderer;
    private readonly IClock _clock;
    private readonly IUnitOfWork _uow;
    private readonly string _portalUrl;

    // Cooldown por conta entre pedidos de recuperação: dentro dessa janela,
    // um novo pedido não gera token nem envia e-mail (o link anterior segue
    // válido). Limita email bombing mesmo furando o rate limit por IP.
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

    public EsqueciSenhaHandler(
        IUsuarioRepository usuarioRepository,
        IRecuperacaoSenhaRepository recuperacaoRepo,
        IEmailService emailService,
        IEmailTemplateRenderer renderer,
        IClock clock,
        IUnitOfWork uow,
        string portalUrl)
    {
        _usuarioRepository = usuarioRepository;
        _recuperacaoRepo   = recuperacaoRepo;
        _emailService      = emailService;
        _renderer          = renderer;
        _clock             = clock;
        _uow               = uow;
        _portalUrl         = portalUrl.TrimEnd('/');
    }

    public async Task HandleAsync(string email, CancellationToken ct = default)
    {
        // Sempre retorna sem erro — não vazar se e-mail existe
        var usuario = await _usuarioRepository.BuscarPorEmailAsync(email, ct);
        if (usuario is null || !usuario.Ativo) return;

        // Cooldown por conta: pedido recente demais não gera token novo nem
        // envia outro e-mail; a resposta continua a mesma e o link anterior
        // segue válido.
        var ultimoPedido = await _recuperacaoRepo.ObterUltimoPedidoAsync(usuario.Id, ct);
        if (ultimoPedido is not null && ultimoPedido.Value > _clock.UtcNow - Cooldown)
            return;

        // Gerar token seguro (32 bytes = 64 chars hex) e calcular o hash SHA-256
        var tokenBruto = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var tokenHash  = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(tokenBruto))).ToLowerInvariant();

        var expiraEm = _clock.UtcNow.AddHours(1);

        // Escritas do repositório participam da transação do handler
        // (IUnitOfWork): invalida os links pendentes anteriores e salva o
        // novo token atomicamente, antes de enviar o e-mail.
        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _recuperacaoRepo.InvalidarPendentesAsync(usuario.Id, ct);
            await _recuperacaoRepo.SalvarAsync(usuario.Id, tokenHash, expiraEm, ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var link = $"{_portalUrl}/redefinir-senha?token={tokenBruto}";
        var variaveis = new Dictionary<string, string>
        {
            // TemplateRenderer faz Replace puro, sem HTML-encoding: o nome
            // (controlado pelo usuário no cadastro) vai codificado para não
            // injetar HTML/link no corpo do e-mail.
            ["NomeUsuario"] = System.Net.WebUtility.HtmlEncode(usuario.Nome),
            ["Link"]        = link,
            ["Expiracao"]   = "1 hora",
            ["AnoAtual"]    = _clock.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        var corpo = _renderer.Renderizar("RecuperacaoSenha", variaveis);
        await _emailService.EnviarAsync(
            destinatario: usuario.Email,
            assunto: "Redefinição de senha — LicenseManager",
            corpoHtml: corpo,
            cancellationToken: ct);
    }
}
