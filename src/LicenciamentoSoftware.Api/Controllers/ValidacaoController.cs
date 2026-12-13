using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Cliente.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Application.Licenca.Commands;
using LicenciamentoSoftware.Application.Licenca.Handlers;
using LicenciamentoSoftware.Application.Licenca.Results;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LicenciamentoSoftware.Api.Controllers;

/// <summary>
/// Endpoints de validação de licença — chamados pelos softwares dos clientes finais.
/// <para>
/// Autenticação: <b>HMAC-SHA256</b> via headers <c>X-Signature</c>, <c>X-Timestamp</c> e <c>X-Nonce</c>.
/// Não usa JWT Bearer. O middleware anti-replay (<c>AntiReplayMiddleware</c>) protege todos os
/// endpoints deste controller automaticamente via <c>UseWhen(/api/validacao)</c>.
/// </para>
/// </summary>
[ApiController]
[Route("api/validacao")]
[EnableRateLimiting("validacao")]
public sealed class ValidacaoController : ControllerBase
{
    private readonly ValidarLoginHandler _validarLoginHandler;
    private readonly HeartbeatHandler _heartbeatHandler;
    private readonly LogoutValidacaoHandler _logoutHandler;
    private readonly ValidarInstalacaoHandler _validarInstalacaoHandler;
    private readonly IHmacLicencaTokenService _hmac;
    private readonly ILicencaTokenRepository _tokenRepo;
    private readonly ILicencaRepository _licencaRepo;
    private readonly IClienteRepository _clienteRepo;
    private readonly IValidacaoLogRepository _logRepo;

    private static readonly JsonSerializerOptions HmacJsonOpts = new()
    {
        PropertyNamingPolicy   = JsonNamingPolicy.CamelCase,
        WriteIndented          = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public ValidacaoController(
        ValidarLoginHandler validarLoginHandler,
        HeartbeatHandler heartbeatHandler,
        LogoutValidacaoHandler logoutHandler,
        ValidarInstalacaoHandler validarInstalacaoHandler,
        IHmacLicencaTokenService hmac,
        ILicencaTokenRepository tokenRepo,
        ILicencaRepository licencaRepo,
        IClienteRepository clienteRepo,
        IValidacaoLogRepository logRepo)
    {
        _validarLoginHandler      = validarLoginHandler;
        _heartbeatHandler         = heartbeatHandler;
        _logoutHandler            = logoutHandler;
        _validarInstalacaoHandler = validarInstalacaoHandler;
        _hmac                     = hmac;
        _tokenRepo                = tokenRepo;
        _licencaRepo              = licencaRepo;
        _clienteRepo              = clienteRepo;
        _logRepo                  = logRepo;
    }

    // =========================================================================
    // POST /api/validacao/login
    // =========================================================================

    /// <summary>
    /// Valida o acesso de um usuário a uma licença.
    /// Suporta os tipos Permanente, Por Período e Por Usuários.
    /// Para licenças Por Instalação, use POST /api/validacao/instalacao.
    /// </summary>
    [HttpPost("login")]
    public async Task<IActionResult> ValidarLogin(
        [FromBody] ValidarLoginRequest request,
        CancellationToken ct)
    {
        var hmacOk = await VerificarHmacAsync(
            request.IdLicenca, body: System.Text.Json.JsonSerializer.Serialize(request, HmacJsonOpts), ct);
        if (!hmacOk)
        {
            await GravarErroTokenAsync(request.IdLicenca, TipoOperacaoValidacao.Login, ct);
            return Unauthorized(new { Erro = "Assinatura HMAC inválida ou token de licença não encontrado." });
        }

        var resultado = await _validarLoginHandler.HandleAsync(
            new ValidarLoginCommand(request.IdLicenca, request.IdentificadorUsuario,
                ObterIpCliente()), ct);

        return resultado switch
        {
            ValidarLoginResult.Sucesso s =>
                Ok(ValidacaoLoginResponse.De(s)),

            ValidarLoginResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),

            ValidarLoginResult.LicencaNaoEncontrada =>
                NotFound(ValidacaoErroResponse.De("Licença não encontrada.", null)),

            ValidarLoginResult.LicencaInativa =>
                UnprocessableEntity(ValidacaoErroResponse.De("Licença inativa.", null)),

            ValidarLoginResult.LicencaSuspensa s =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    StatusFinanceiroValidacao.MensagemLicencaSuspensa, s.Financeiro)),

            ValidarLoginResult.LicencaCancelada c =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    StatusFinanceiroValidacao.MensagemLicencaCancelada, c.Financeiro)),

            ValidarLoginResult.LicencaExpirada e =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    "Licença expirada. Renove o período para continuar.", e.Financeiro)),

            ValidarLoginResult.LimiteUsuariosAtingido l =>
                StatusCode(StatusCodes.Status429TooManyRequests,
                    ValidacaoErroResponse.De(
                        $"Limite de {l.QuantidadeMaxima} usuário(s) simultâneo(s) atingido.",
                        l.Financeiro)),

            ValidarLoginResult.LimiteSessionsPorUsuarioAtingido l =>
                StatusCode(StatusCodes.Status429TooManyRequests,
                    ValidacaoErroResponse.De(
                        $"Limite de {l.MaxSessoesPorUsuario} sessão(ões) por usuário atingido.",
                        l.Financeiro)),

            ValidarLoginResult.TipoLicencaIncompativel t =>
                UnprocessableEntity(ValidacaoErroResponse.De(t.Motivo, t.Financeiro)),

            _ => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }

    // =========================================================================
    // POST /api/validacao/heartbeat
    // =========================================================================

    /// <summary>
    /// Registra atividade em uma sessão ativa (keep-alive).
    /// Deve ser chamado periodicamente pelo software cliente para evitar
    /// encerramento automático por inatividade.
    /// </summary>
    [HttpPost("heartbeat")]
    public async Task<IActionResult> Heartbeat(
        [FromBody] HeartbeatRequest request,
        CancellationToken ct)
    {
        var hmacOk = await VerificarHmacAsync(
            request.IdLicenca, body: System.Text.Json.JsonSerializer.Serialize(request, HmacJsonOpts), ct);
        if (!hmacOk)
        {
            await GravarErroTokenAsync(request.IdLicenca, TipoOperacaoValidacao.Heartbeat, ct);
            return Unauthorized(new { Erro = "Assinatura HMAC inválida ou token de licença não encontrado." });
        }

        var resultado = await _heartbeatHandler.HandleAsync(
            new HeartbeatCommand(request.IdLicenca, request.IdSessao,
                ObterIpCliente()), ct);

        return resultado switch
        {
            HeartbeatResult.Sucesso          => NoContent(),
            HeartbeatResult.SessaoNaoEncontrada => NotFound(new { Erro = "Sessão não encontrada." }),
            HeartbeatResult.SessaoEncerrada  => UnprocessableEntity(new { Erro = "Sessão encerrada." }),
            HeartbeatResult.AcessoNegado     => Forbid(),
            _                                => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }

    // =========================================================================
    // POST /api/validacao/logout
    // =========================================================================

    /// <summary>
    /// Encerra explicitamente uma sessão de validação.
    /// Operação idempotente: sessão já encerrada retorna 204 sem erro.
    /// </summary>
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(
        [FromBody] LogoutValidacaoRequest request,
        CancellationToken ct)
    {
        var hmacOk = await VerificarHmacAsync(
            request.IdLicenca, body: System.Text.Json.JsonSerializer.Serialize(request, HmacJsonOpts), ct);
        if (!hmacOk)
        {
            await GravarErroTokenAsync(request.IdLicenca, TipoOperacaoValidacao.Logout, ct);
            return Unauthorized(new { Erro = "Assinatura HMAC inválida ou token de licença não encontrado." });
        }

        var resultado = await _logoutHandler.HandleAsync(
            new LogoutValidacaoCommand(request.IdLicenca, request.IdSessao,
                ObterIpCliente()), ct);

        return resultado switch
        {
            LogoutValidacaoResult.Sucesso            => NoContent(),
            LogoutValidacaoResult.SessaoNaoEncontrada => NotFound(new { Erro = "Sessão não encontrada." }),
            LogoutValidacaoResult.AcessoNegado       => Forbid(),
            _                                        => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }

    // =========================================================================
    // POST /api/validacao/instalacao
    // =========================================================================

    /// <summary>
    /// Valida e registra a instalação de um software em uma máquina.
    /// Exclusivo para licenças do tipo Por Instalação.
    /// Operação idempotente: máquina já registrada retorna 200 com JaRegistrada=true.
    /// </summary>
    [HttpPost("instalacao")]
    public async Task<IActionResult> ValidarInstalacao(
        [FromBody] ValidarInstalacaoRequest request,
        CancellationToken ct)
    {
        var hmacOk = await VerificarHmacAsync(
            request.IdLicenca, body: System.Text.Json.JsonSerializer.Serialize(request, HmacJsonOpts), ct);
        if (!hmacOk)
        {
            await GravarErroTokenAsync(request.IdLicenca, TipoOperacaoValidacao.Instalacao, ct);
            return Unauthorized(new { Erro = "Assinatura HMAC inválida ou token de licença não encontrado." });
        }

        var resultado = await _validarInstalacaoHandler.HandleAsync(
            new ValidarInstalacaoCommand(request.IdLicenca, request.IdentificadorMaquina,
                ObterIpCliente()), ct);

        return resultado switch
        {
            ValidarInstalacaoResult.Sucesso s =>
                Ok(ValidacaoInstalacaoResponse.De(s)),

            ValidarInstalacaoResult.Invalido i =>
                UnprocessableEntity(new { Erros = i.Erros }),

            ValidarInstalacaoResult.LicencaNaoEncontrada =>
                NotFound(ValidacaoErroResponse.De("Licença não encontrada.", null)),

            ValidarInstalacaoResult.LicencaInativa =>
                UnprocessableEntity(ValidacaoErroResponse.De("Licença inativa.", null)),

            ValidarInstalacaoResult.LicencaSuspensa s =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    StatusFinanceiroValidacao.MensagemLicencaSuspensa, s.Financeiro)),

            ValidarInstalacaoResult.LicencaCancelada c =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    StatusFinanceiroValidacao.MensagemLicencaCancelada, c.Financeiro)),

            ValidarInstalacaoResult.LicencaExpirada e =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    "Licença expirada. Renove o período para continuar.", e.Financeiro)),

            ValidarInstalacaoResult.InstalacaoNovaRecusadaFinanceiro r =>
                UnprocessableEntity(ValidacaoErroResponse.De(
                    "Nova instalação recusada: licença com pendência " +
                    $"financeira (estágio {r.Financeiro.EstagioCalculado} — " +
                    $"{r.Financeiro.StatusFinanceiroCalculado}). Regularize o " +
                    "título vencido para instalar em uma máquina nova; " +
                    "máquinas já registradas seguem validando e a " +
                    "troca de máquina continua permitida.",
                    r.Financeiro)),

            ValidarInstalacaoResult.LimiteInstalacoesAtingido l =>
                StatusCode(StatusCodes.Status429TooManyRequests,
                    ValidacaoErroResponse.De(
                        $"Limite de {l.QuantidadeMaxima} instalação(ões) atingido.",
                        l.Financeiro)),

            ValidarInstalacaoResult.TipoLicencaIncompativel t =>
                UnprocessableEntity(ValidacaoErroResponse.De(t.Motivo, t.Financeiro)),

            _ => Problem("Ocorreu um erro inesperado. Tente novamente mais tarde.", statusCode: 500, title: "Erro interno do servidor"),
        };
    }

    // =========================================================================
    // Helper privado — verificação HMAC
    // =========================================================================

    /// <summary>
    /// Verifica a autenticidade da requisição em dois passos:
    /// <list type="number">
    ///   <item>
    ///     Confirma que o <c>X-Token</c> (segredo em texto puro enviado pelo cliente)
    ///     corresponde ao hash BCrypt armazenado para a licença — via
    ///     <see cref="IHmacLicencaTokenService.VerificarHashSegredo"/>.
    ///   </item>
    ///   <item>
    ///     Valida a assinatura HMAC-SHA256 do <c>X-Signature</c> calculada sobre
    ///     <c>{idLicenca}:{X-Timestamp}:{body}</c> usando o segredo em texto puro.
    ///   </item>
    /// </list>
    /// Headers obrigatórios: <c>X-Token</c>, <c>X-Timestamp</c>, <c>X-Signature</c>, <c>X-Nonce</c>.
    /// (<c>X-Timestamp</c> e <c>X-Nonce</c> já foram validados pelo AntiReplayMiddleware.)
    /// </summary>
    private async Task<bool> VerificarHmacAsync(
        Guid idLicenca, string body, CancellationToken ct)
    {
        // X-Token: segredo em texto puro fornecido pelo cliente
        if (!Request.Headers.TryGetValue("X-Token", out var tokenRaw)
            || string.IsNullOrWhiteSpace(tokenRaw))
            return false;

        // X-Timestamp: já validado pelo AntiReplayMiddleware mas precisamos para o HMAC
        if (!Request.Headers.TryGetValue("X-Timestamp", out var timestampRaw)
            || string.IsNullOrWhiteSpace(timestampRaw))
            return false;

        // X-Signature: assinatura HMAC-SHA256 calculada pelo cliente
        if (!Request.Headers.TryGetValue("X-Signature", out var signatureRaw)
            || string.IsNullOrWhiteSpace(signatureRaw))
            return false;

        // Busca o token ativo da licença (contém o hash BCrypt do segredo)
        var tokenInfo = await _tokenRepo.BuscarAtivoporLicencaAsync(idLicenca, ct);
        if (tokenInfo is null)
            return false;

        // Fase 12.1 — bloqueia validação se a empresa (tenant) estiver encerrada/inativa
        var licenca = await _licencaRepo.BuscarPorIdAsync(idLicenca, ct);
        if (licenca is not null)
        {
            var cliente = await _clienteRepo.BuscarPorIdAsync(licenca.IdCliente, ct);
            if (cliente is not null && !cliente.Ativo)
                return false;
        }

        var segredoTexto = tokenRaw.ToString();

        // Passo 1: confirma que o segredo pertence à licença (BCrypt verify)
        if (!_hmac.VerificarHashSegredo(segredoTexto, tokenInfo.SegredoHash))
            return false;

        // Passo 2: valida a assinatura HMAC-SHA256
        return _hmac.ValidarAssinatura(
            idLicenca,
            body,
            timestampRaw.ToString(),
            segredoTexto,
            signatureRaw.ToString());
    }

    // =========================================================================
    // Helper privado — log de erro de token
    // =========================================================================

    /// <summary>
    /// Grava no validacao_log uma tentativa negada por token HMAC inválido.
    /// Fire-and-forget seguro — não bloqueia a resposta 401.
    /// </summary>
    private async Task GravarErroTokenAsync(Guid idLicenca, string tipoOperacao, CancellationToken ct)
    {
        try
        {
            await _logRepo.InserirAsync(
                idLicenca,
                tipoOperacao,
                resultado:   "erro",
                motivoErro:  MotivoErroValidacao.TokenInvalido,
                ipOrigem:    ObterIpCliente(),
                ct);
        }
        catch
        {
            // Falha no log não deve impedir a resposta 401
        }
    }

    /// <summary>
    /// Retorna o IP real do cliente, considerando Cloudflare (CF-Connecting-IP),
    /// proxy reverso (X-Forwarded-For) e conexão direta (RemoteIpAddress).
    /// </summary>
    private string? ObterIpCliente()
    {
        // Cloudflare injeta o IP real do visitante neste header
        if (Request.Headers.TryGetValue("CF-Connecting-IP", out var cfIp)
            && !string.IsNullOrWhiteSpace(cfIp))
            return cfIp.ToString();

        // Fallback: primeiro IP da cadeia X-Forwarded-For
        if (Request.Headers.TryGetValue("X-Forwarded-For", out var xffIp)
            && !string.IsNullOrWhiteSpace(xffIp))
            return xffIp.ToString().Split(',')[0].Trim();

        // Conexão direta (sem proxy)
        return HttpContext.Connection.RemoteIpAddress?.ToString();
    }
}

    // =========================================================================
    // Request DTOs
    // =========================================================================

public sealed record ValidarLoginRequest(
    Guid IdLicenca,
    string IdentificadorUsuario);

public sealed record HeartbeatRequest(
    Guid IdLicenca,
    Guid IdSessao);

public sealed record LogoutValidacaoRequest(
    Guid IdLicenca,
    Guid IdSessao);

public sealed record ValidarInstalacaoRequest(
    Guid IdLicenca,
    string IdentificadorMaquina);


// =========================================================================
// Response DTOs — campos financeiros aditivos (tarefa 2.3, decisão E6)
// =========================================================================

/// <summary>
/// Campos do status financeiro na resposta de validação
/// (decisão E6): presentes só quando há contrato financeiro
/// com a flag do vendedor ligada. Sem contrato, todos vêm
/// nulos e são omitidos do JSON — o corpo fica idêntico ao
/// anterior ao módulo (T2.3.1), e SDKs antigos não quebram.
/// Nomes em português, serializados em camelCase como o
/// restante da API: estagio, statusFinanceiro, vencimento,
/// quantidadeContratada, prazoXDias, diasAtraso,
/// proximoMarcoEm e mensagem (só nos estágios 4 e 5). Desde a
/// tarefa 2.6, estagio/statusFinanceiro são o APLICADO (efeito
/// que já vale) e estagioCalculado/aguardandoConfirmacao/
/// efeitoAdiadoEm dizem o calculado pendente de clique do
/// vendedor ou de dia útil (decisões E2/E7).
/// Datas sem hora, no formato AAAA-MM-DD.
/// </summary>
public abstract record ValidacaoFinanceiroResponse
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Estagio { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StatusFinanceiro { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? Vencimento { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? QuantidadeContratada { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PrazoXDias { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DiasAtraso { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? ProximoMarcoEm { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mensagem { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? EstagioCalculado { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AguardandoConfirmacao { get; private set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? EfeitoAdiadoEm { get; private set; }

    protected void PreencherFinanceiro(StatusFinanceiroValidacao? financeiro)
    {
        if (financeiro is null)
            return;
        Estagio = financeiro.Estagio;
        StatusFinanceiro = financeiro.StatusFinanceiro;
        Vencimento = financeiro.Vencimento is { } vencimento
            ? DateOnly.FromDateTime(vencimento)
            : null;
        QuantidadeContratada = financeiro.QuantidadeContratada;
        PrazoXDias = financeiro.PrazoXDias;
        DiasAtraso = financeiro.DiasAtraso;
        ProximoMarcoEm = financeiro.ProximoMarcoEm is { } marco
            ? DateOnly.FromDateTime(marco)
            : null;
        Mensagem = financeiro.Mensagem;
        EstagioCalculado = financeiro.EstagioCalculado;
        AguardandoConfirmacao = financeiro.AguardandoConfirmacao;
        EfeitoAdiadoEm = financeiro.EfeitoAdiadoAte is { } adiado
            ? DateOnly.FromDateTime(adiado)
            : null;
    }
}

/// <summary>Resposta 200 de POST /api/validacao/login.</summary>
public sealed record ValidacaoLoginResponse : ValidacaoFinanceiroResponse
{
    public bool Autorizado { get; init; }
    public Guid? IdSessao { get; init; }

    public static ValidacaoLoginResponse De(ValidarLoginResult.Sucesso sucesso)
    {
        var resposta = new ValidacaoLoginResponse
        {
            Autorizado = true,
            IdSessao = sucesso.IdSessao,
        };
        resposta.PreencherFinanceiro(sucesso.Financeiro);
        return resposta;
    }
}

/// <summary>Resposta 200 de POST /api/validacao/instalacao.</summary>
public sealed record ValidacaoInstalacaoResponse : ValidacaoFinanceiroResponse
{
    public bool Autorizado { get; init; }
    public Guid IdInstalacao { get; init; }
    public bool JaRegistrada { get; init; }

    public static ValidacaoInstalacaoResponse De(
        ValidarInstalacaoResult.Sucesso sucesso)
    {
        var resposta = new ValidacaoInstalacaoResponse
        {
            Autorizado = true,
            IdInstalacao = sucesso.IdInstalacao,
            JaRegistrada = sucesso.JaRegistrada,
        };
        resposta.PreencherFinanceiro(sucesso.Financeiro);
        return resposta;
    }
}

/// <summary>
/// Corpo de erro da validação: o campo erro de sempre, mais
/// os campos financeiros aditivos quando há contrato com a
/// flag ligada. Nos estágios 4 e 5, erro e mensagem trazem a
/// mensagem-padrão ("Licença suspensa." / "Licença
/// cancelada.") para o software do vendedor mostrar.
/// </summary>
public sealed record ValidacaoErroResponse : ValidacaoFinanceiroResponse
{
    public string Erro { get; init; } = string.Empty;

    public static ValidacaoErroResponse De(
        string erro, StatusFinanceiroValidacao? financeiro)
    {
        var resposta = new ValidacaoErroResponse { Erro = erro };
        resposta.PreencherFinanceiro(financeiro);
        return resposta;
    }
}
