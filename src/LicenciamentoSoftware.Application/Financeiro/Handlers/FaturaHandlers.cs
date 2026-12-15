using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Lista de faturas do vendedor (Fase 3, tarefa 3.4,
/// spec 4.4): fotografia da emissão com status derivado
/// na leitura. Flag desligada responde módulo inativo,
/// sem vazar dado (D7); o PDF baixável/re-enviável é a
/// tarefa 3.5 (handlers no fim deste arquivo).
/// </summary>
public sealed class ListarFaturasHandler
{
    private readonly IContratoRepository _repo;

    public ListarFaturasHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarFaturasResult> HandleAsync(
        Guid idCliente, string? status, string? clienteFinal,
        Guid? contratoId, int pagina, int tamanhoPagina,
        CancellationToken ct = default)
    {
        if (status is not null
            && status is not ("a_vencer" or "vencida" or "paga"
                or "renegociada" or "cancelada"))
            return new ListarFaturasResult.Invalido(
                ["Status inválido: use a_vencer, vencida, paga, renegociada ou cancelada."]);

        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarFaturasResult.ModuloInativo();

        var resultado = await _repo.ListarFaturasAsync(
            idCliente, status, clienteFinal, contratoId,
            Math.Max(pagina, 1),
            Math.Clamp(tamanhoPagina, 1, 100), ct);
        return new ListarFaturasResult.Sucesso(resultado);
    }
}

public abstract record ListarFaturasResult
{
    private ListarFaturasResult() { }
    public sealed record Sucesso(PagedResult<FaturaResult> Pagina)
        : ListarFaturasResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : ListarFaturasResult;
    public sealed record ModuloInativo : ListarFaturasResult;
}

/// <summary>
/// Detalhe da fatura do vendedor, com a cadeia
/// original → substituta navegável (spec 4.2). Fatura
/// de outro vendedor ou flag desligada: não encontrada,
/// sem vazar dado.
/// </summary>
public sealed class BuscarFaturaHandler
{
    private readonly IContratoRepository _repo;

    public BuscarFaturaHandler(IContratoRepository repo) => _repo = repo;

    public async Task<BuscarFaturaResult> HandleAsync(
        Guid idCliente, Guid faturaId,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new BuscarFaturaResult.NaoEncontrada();

        var fatura = await _repo.BuscarFaturaAsync(
            idCliente, faturaId, ct);
        return fatura is null
            ? new BuscarFaturaResult.NaoEncontrada()
            : new BuscarFaturaResult.Sucesso(fatura);
    }
}

public abstract record BuscarFaturaResult
{
    private BuscarFaturaResult() { }
    public sealed record Sucesso(FaturaResult Fatura)
        : BuscarFaturaResult;
    public sealed record NaoEncontrada : BuscarFaturaResult;
}

/// <summary>
/// Emissão sob demanda da fatura de título anterior à
/// Fase 3 (decisão F5): uma a uma, pela tela, sem
/// geração retroativa em massa no deploy. Título que já
/// tem fatura devolve a existente — emitir de novo é
/// no-op idempotente, nunca duplicata nem número novo.
/// Título de outro vendedor ou flag desligada: 404.
/// </summary>
public sealed class EmitirFaturaTituloHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly CobrancaPixService? _cobrancasPix;
    private readonly IClock? _clock;

    public EmitirFaturaTituloHandler(
        IContratoRepository repo, IUnitOfWork uow,
        CobrancaPixService? cobrancasPix = null,
        IClock? clock = null)
    {
        _repo = repo;
        _uow = uow;
        _cobrancasPix = cobrancasPix;
        _clock = clock;
    }

    public async Task<EmitirFaturaResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid tituloId,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new EmitirFaturaResult.NaoEncontrada();

        var titulo = await _repo.BuscarTituloDoVendedorAsync(
            idCliente, tituloId, ct);
        if (titulo is null)
            return new EmitirFaturaResult.NaoEncontrada();

        FaturaResult fatura;
        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var emitida = await _repo.EmitirFaturaAsync(
                _uow.Connection, _uow.Transaction,
                tituloId, idUsuario, "sob_demanda", ct);
            if (emitida is null)
            {
                await _uow.RollbackAsync(ct);
                return new EmitirFaturaResult.NaoEncontrada();
            }
            fatura = emitida;
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        // Cobrança Pix junto com a fatura (tarefa
        // 4.3, G2): passo separado depois do commit
        // — falha do provedor não desfaz a fatura,
        // fica registrada e o job tenta de novo.
        if (_cobrancasPix is not null)
        {
            var hoje = BaixarFaturaPdfHandler
                .AgoraSaoPaulo(
                    _clock ?? new RelogioSistema()).Date;
            await _cobrancasPix.GarantirAsync(
                idCliente, fatura, hoje, idUsuario,
                origemAutomatica: false, ct);
            fatura = await _repo.BuscarFaturaAsync(
                idCliente, fatura.Id, ct) ?? fatura;
        }
        return new EmitirFaturaResult.Sucesso(fatura);
    }
}

public abstract record EmitirFaturaResult
{
    private EmitirFaturaResult() { }
    public sealed record Sucesso(FaturaResult Fatura)
        : EmitirFaturaResult;
    public sealed record NaoEncontrada : EmitirFaturaResult;
}

/// <summary>
/// Download do PDF da fatura pelo vendedor (Fase 3,
/// tarefa 3.5, decisões F4/F6): gerado na hora a
/// partir da fotografia da emissão, sem arquivo
/// guardado e sem link público — o vendedor envia
/// pelos canais dele (ex.: WhatsApp). Leitor baixa
/// (consulta, D7); fatura de outro vendedor ou flag
/// desligada: não encontrada, sem vazar dado. Cada
/// download grava trilha 'fatura_pdf_baixado'
/// (spec 4.5).
/// </summary>
public sealed class BaixarFaturaPdfHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly IGeradorFaturaPdf _gerador;
    private readonly IClock _clock;
    private readonly CobrancaPixService? _cobrancasPix;

    public BaixarFaturaPdfHandler(
        IContratoRepository repo, IUnitOfWork uow,
        IGeradorFaturaPdf gerador, IClock clock,
        CobrancaPixService? cobrancasPix = null)
    {
        _repo = repo;
        _uow = uow;
        _gerador = gerador;
        _clock = clock;
        _cobrancasPix = cobrancasPix;
    }

    public async Task<BaixarFaturaPdfResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid faturaId,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new BaixarFaturaPdfResult.NaoEncontrada();

        var fatura = await _repo.BuscarFaturaAsync(
            idCliente, faturaId, ct);
        if (fatura is null)
            return new BaixarFaturaPdfResult.NaoEncontrada();

        var geradoEm = AgoraSaoPaulo(_clock);
        // Pix sincronizado na geração (tarefa 4.3):
        // nova tentativa se a criação falhou, QR só
        // enquanto válido, expirado com total
        // atualizado depois do vencimento (G1/G2).
        var pix = _cobrancasPix is null
            ? null
            : await _cobrancasPix.PrepararPdfAsync(
                idCliente, fatura, geradoEm, idUsuario,
                origemAutomatica: false, ct);
        var documento = _gerador.Gerar(
            fatura, geradoEm, pix);

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction,
                fatura.ContratoId, fatura.TituloId,
                "fatura_pdf_baixado",
                $"PDF da fatura {fatura.Numero} baixado pelo " +
                "vendedor para envio manual (sem link " +
                "público, F4).",
                idUsuario,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    FaturaId = fatura.Id,
                    Numero = fatura.Numero,
                    Status = fatura.Status,
                    NomeArquivo = documento.NomeArquivo,
                }),
                "vendedor", ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        return new BaixarFaturaPdfResult.Sucesso(documento);
    }

    internal static DateTime AgoraSaoPaulo(IClock clock) =>
        LicenciamentoSoftware.Domain.ValueObjects
            .ReguaInadimplencia.AgoraLocal(
                new DateTimeOffset(
                    DateTime.SpecifyKind(
                        clock.UtcNow, DateTimeKind.Utc)));
}

public abstract record BaixarFaturaPdfResult
{
    private BaixarFaturaPdfResult() { }
    public sealed record Sucesso(FaturaPdfDocumento Documento)
        : BaixarFaturaPdfResult;
    public sealed record NaoEncontrada : BaixarFaturaPdfResult;
}

/// <summary>
/// Reenvio manual da fatura em PDF por e-mail, pela
/// tela do vendedor (Fase 3, tarefa 3.5, decisões
/// F3/F4): mesmo remetente da plataforma com nome e
/// responder-para do vendedor, PDF anexado, sem link
/// público. É a saída manual quando o aviso
/// automático falhou ou foi suprimido por opt-out —
/// o marco automático não é reenviado em loop (F7),
/// mas o vendedor pode reenviar quantas vezes
/// quiser, inclusive com opt-out registrado (o
/// opt-out suprime o automático, nunca a ação manual
/// do vendedor). OperadorCliente (D7); fatura de
/// outro vendedor ou flag desligada: 404. Sucesso e
/// falha gravam trilha 'fatura_reenviada' com
/// destinatário e motivo (spec 4.5); o primeiro
/// sucesso marca a fatura como enviada na leitura.
/// </summary>
public sealed class ReenviarFaturaEmailHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly IGeradorFaturaPdf _gerador;
    private readonly IEmailService _email;
    private readonly IClock _clock;
    private readonly CobrancaPixService? _cobrancasPix;

    public ReenviarFaturaEmailHandler(
        IContratoRepository repo, IUnitOfWork uow,
        IGeradorFaturaPdf gerador, IEmailService email,
        IClock clock,
        CobrancaPixService? cobrancasPix = null)
    {
        _repo = repo;
        _uow = uow;
        _gerador = gerador;
        _email = email;
        _clock = clock;
        _cobrancasPix = cobrancasPix;
    }

    public async Task<ReenviarFaturaResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid faturaId,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ReenviarFaturaResult.NaoEncontrada();

        var fatura = await _repo.BuscarFaturaAsync(
            idCliente, faturaId, ct);
        if (fatura is null)
            return new ReenviarFaturaResult.NaoEncontrada();

        var envio = await _repo.ObterDadosAvisoAsync(
            idCliente, fatura.ContratoId, ct);
        var destinatario = (string.IsNullOrWhiteSpace(
                envio?.EmailCobranca)
            ? envio?.ClienteFinalEmail ?? fatura.ClienteFinalEmail
            : envio.EmailCobranca)?.Trim();
        if (string.IsNullOrWhiteSpace(destinatario))
        {
            return new ReenviarFaturaResult.Invalido(
                ["Cliente final sem e-mail de cobrança " +
                 "cadastrado: corrija o e-mail ou baixe o " +
                 "PDF e envie pelo seu canal."]);
        }

        var geradoEm =
            BaixarFaturaPdfHandler.AgoraSaoPaulo(_clock);
        var pix = _cobrancasPix is null
            ? null
            : await _cobrancasPix.PrepararPdfAsync(
                idCliente, fatura, geradoEm, idUsuario,
                origemAutomatica: false, ct);
        var documento = _gerador.Gerar(
            fatura, geradoEm, pix);
        var vendedorNome = envio?.VendedorNome
            ?? fatura.EmissorNome;
        var email = new EmailCobranca(
            destinatario,
            $"Fatura {fatura.Numero} — " +
            AvisosCobrancaService.FormatarReais(
                fatura.ValorCentavos) +
            ", vencimento " + fatura.Vencimento.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture),
            MontarCorpo(fatura, vendedorNome),
            $"{vendedorNome} via LicenseManager",
            envio?.VendedorEmail ?? fatura.EmissorEmail,
            [new AnexoEmail(
                documento.NomeArquivo, "application/pdf",
                documento.Conteudo)]);

        string resultado;
        string? motivo = null;
        try
        {
            await _email.EnviarCobrancaAsync(email, ct);
            resultado = "enviado";
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            resultado = "falhou";
            motivo = $"{ex.GetType().Name}: {ex.Message}";
            if (motivo.Length > 500)
                motivo = motivo[..500];
        }

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction,
                fatura.ContratoId, fatura.TituloId,
                "fatura_reenviada",
                resultado == "enviado"
                    ? $"Fatura {fatura.Numero} reenviada " +
                      "manualmente por e-mail com PDF " +
                      $"anexado para {destinatario}."
                    : $"Reenvio manual da fatura " +
                      $"{fatura.Numero} falhou para " +
                      $"{destinatario}: {motivo}",
                idUsuario,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    Canal = "email",
                    FaturaId = fatura.Id,
                    Numero = fatura.Numero,
                    Destinatario = destinatario,
                    Resultado = resultado,
                    Motivo = motivo,
                    NomeArquivo = documento.NomeArquivo,
                }),
                "vendedor", ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        return resultado == "enviado"
            ? new ReenviarFaturaResult.Sucesso(
                fatura.Numero, destinatario)
            : new ReenviarFaturaResult.Falhou(
                [motivo ?? "Falha ao enviar o e-mail."]);
    }

    private static string MontarCorpo(
        FaturaResult fatura, string vendedorNome)
    {
        var cliente = System.Net.WebUtility.HtmlEncode(
            fatura.ClienteFinalNome);
        var vendedor = System.Net.WebUtility.HtmlEncode(
            vendedorNome);
        return
            $"<p>Olá, {cliente}.</p>" +
            $"<p>Segue anexada em PDF a fatura " +
            $"{fatura.Numero}, de " +
            $"{AvisosCobrancaService.FormatarReais(fatura.ValorCentavos)}, " +
            "com vencimento em " + fatura.Vencimento.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture) + ". " +
            "A fatura completa está no anexo, sem " +
            "precisar de conta ou login.</p>" +
            "<p>Após o vencimento incidem multa de " +
            $"{fatura.MultaPercentual.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}% " +
            "e juros de " +
            $"{fatura.JurosMensalPercentual.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}% " +
            "ao mês sobre o saldo, conforme o contrato; " +
            "o total com encargos é calculado na hora " +
            "do pagamento pelo banco/provedor.</p>" +
            "<p>Se o pagamento já foi feito, desconsidere " +
            "este e-mail. Para falar com quem cobra, " +
            $"responda este e-mail: ele chega para {vendedor}.</p>" +
            $"<p>{vendedor} via LicenseManager</p>";
    }
}

public abstract record ReenviarFaturaResult
{
    private ReenviarFaturaResult() { }
    public sealed record Sucesso(
        string FaturaNumero, string Destinatario)
        : ReenviarFaturaResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : ReenviarFaturaResult;
    public sealed record Falhou(IReadOnlyList<string> Erros)
        : ReenviarFaturaResult;
    public sealed record NaoEncontrada : ReenviarFaturaResult;
}

/// <summary>
/// Relógio do sistema para handlers sem IClock
/// injetado (dublês antigos): só a data em
/// America/Sao_Paulo importa para a cobrança Pix.
/// </summary>
internal sealed class RelogioSistema : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>
/// Registro da referência do documento fiscal do
/// vendedor na fatura (Fase 3, tarefa 3.6, issue
/// #295): tipo (NF-e/NFS-e/recibo) + número/chave,
/// texto livre validado por tamanho — a emissão
/// fiscal continua no sistema do vendedor e a fatura
/// deixa claro que é documento de cobrança, não nota
/// fiscal. É o único campo da fatura que muda depois
/// da emissão, justamente porque o documento fiscal
/// pode nascer depois da cobrança; a fotografia
/// continua imutável (trigger da V025 no banco).
/// Registrar, corrigir e limpar (tipo e número
/// vazios) grava trilha 'fatura_referencia_fiscal'
/// com quem/quando e o antes/depois (spec 4.5);
/// salvar o mesmo valor de novo é no-op sem trilha
/// nova. Sem referência, nada é inventado: o campo
/// fica vazio e a fatura continua válida como
/// cobrança. OperadorCliente (D7); fatura de outro
/// vendedor ou flag desligada: não encontrada, sem
/// vazar dado.
/// </summary>
public sealed class RegistrarReferenciaFiscalFaturaHandler
{
    public const int TipoTamanhoMaximo = 30;
    public const int NumeroTamanhoMaximo = 100;

    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public RegistrarReferenciaFiscalFaturaHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<RegistrarReferenciaFiscalResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario, Guid faturaId,
            string? tipo, string? numero,
            CancellationToken ct = default)
    {
        var tipoLimpo = Limpar(tipo);
        var numeroLimpo = Limpar(numero);

        // Tipo e número andam juntos: os dois vazios
        // limpam a referência; um só é referência pela
        // metade, que não aponta documento nenhum.
        if ((tipoLimpo is null) != (numeroLimpo is null))
        {
            return new RegistrarReferenciaFiscalResult.Invalido(
                ["Informe o tipo e o número/chave do " +
                 "documento fiscal, ou deixe os dois " +
                 "vazios para limpar a referência."]);
        }
        if (tipoLimpo is not null
            && tipoLimpo.Length > TipoTamanhoMaximo)
        {
            return new RegistrarReferenciaFiscalResult.Invalido(
                [$"Tipo do documento fiscal com no máximo " +
                 $"{TipoTamanhoMaximo} caracteres " +
                 "(ex.: NF-e, NFS-e, recibo)."]);
        }
        if (numeroLimpo is not null
            && numeroLimpo.Length > NumeroTamanhoMaximo)
        {
            return new RegistrarReferenciaFiscalResult.Invalido(
                [$"Número/chave do documento fiscal com " +
                 $"no máximo {NumeroTamanhoMaximo} " +
                 "caracteres."]);
        }
        if ((tipoLimpo is not null
                && tipoLimpo.Any(char.IsControl))
            || (numeroLimpo is not null
                && numeroLimpo.Any(char.IsControl)))
        {
            return new RegistrarReferenciaFiscalResult.Invalido(
                ["Referência fiscal sem quebras de linha " +
                 "nem caracteres de controle."]);
        }

        if (!await _repo.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new RegistrarReferenciaFiscalResult
                .NaoEncontrada();

        var fatura = await _repo.BuscarFaturaAsync(
            idCliente, faturaId, ct);
        if (fatura is null)
            return new RegistrarReferenciaFiscalResult
                .NaoEncontrada();

        // Mesmo valor de novo: no-op idempotente, sem
        // trilha nova fingindo uma mudança.
        if (fatura.ReferenciaFiscalTipo == tipoLimpo
            && fatura.ReferenciaFiscalNumero == numeroLimpo)
        {
            return new RegistrarReferenciaFiscalResult
                .Sucesso(fatura);
        }

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var atualizada = await _repo
                .AtualizarReferenciaFiscalFaturaAsync(
                    _uow.Connection, _uow.Transaction,
                    idCliente, faturaId,
                    tipoLimpo, numeroLimpo, idUsuario, ct);
            if (atualizada is null)
            {
                await _uow.RollbackAsync(ct);
                return new RegistrarReferenciaFiscalResult
                    .NaoEncontrada();
            }

            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction,
                fatura.ContratoId, fatura.TituloId,
                "fatura_referencia_fiscal",
                Descricao(fatura, tipoLimpo, numeroLimpo),
                idUsuario,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    Origem = "manual",
                    FaturaId = fatura.Id,
                    Numero = fatura.Numero,
                    ReferenciaFiscalTipoAnterior =
                        fatura.ReferenciaFiscalTipo,
                    ReferenciaFiscalNumeroAnterior =
                        fatura.ReferenciaFiscalNumero,
                    ReferenciaFiscalTipo = tipoLimpo,
                    ReferenciaFiscalNumero = numeroLimpo,
                }),
                "vendedor", ct);
            await _uow.CommitAsync(ct);
            return new RegistrarReferenciaFiscalResult
                .Sucesso(atualizada);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }
    }

    private static string? Limpar(string? valor) =>
        string.IsNullOrWhiteSpace(valor)
            ? null
            : valor.Trim();

    private static string Descricao(
        FaturaResult fatura, string? tipo, string? numero)
    {
        if (tipo is null || numero is null)
        {
            return $"Referência fiscal removida da fatura " +
                   $"{fatura.Numero} (era " +
                   $"{fatura.ReferenciaFiscalTipo} " +
                   $"{fatura.ReferenciaFiscalNumero}); a " +
                   "fatura continua documento de cobrança, " +
                   "não nota fiscal.";
        }
        var acao = fatura.ReferenciaFiscalTipo is null
            ? "registrada"
            : "atualizada";
        return $"Referência fiscal {acao} na fatura " +
               $"{fatura.Numero}: {tipo} {numero} " +
               "(documento emitido no sistema do " +
               "vendedor; a fatura é documento de " +
               "cobrança, não nota fiscal).";
    }
}

public abstract record RegistrarReferenciaFiscalResult
{
    private RegistrarReferenciaFiscalResult() { }
    public sealed record Sucesso(FaturaResult Fatura)
        : RegistrarReferenciaFiscalResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : RegistrarReferenciaFiscalResult;
    public sealed record NaoEncontrada
        : RegistrarReferenciaFiscalResult;
}
