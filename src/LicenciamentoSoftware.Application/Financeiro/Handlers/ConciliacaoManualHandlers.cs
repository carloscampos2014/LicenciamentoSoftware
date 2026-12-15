using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Ações da tela de conciliação manual (Fase 4,
/// tarefa 4.7, critério da issue #302): vincular ao
/// título certo, baixar parcial mantendo o saldo,
/// virar crédito para o título seguinte ou devolver e
/// cancelar a baixa — mais confirmar ciência para o
/// fato sem dinheiro a resolver. Cada item lista só
/// as ações que fazem sentido para o motivo dele;
/// resolver grava quem/quando/motivo na trilha e o
/// item sai dos pendentes sem sumir do histórico.
/// </summary>
public static class AcoesConciliacao
{
    public const string VincularTitulo = "vincular_titulo";
    public const string BaixarParcial = "baixar_parcial";
    public const string CreditoProximoTitulo =
        "credito_proximo_titulo";
    public const string Devolver = "devolver";
    public const string CancelarBaixa = "cancelar_baixa";
    public const string Confirmar = "confirmar";

    private static readonly string[] Todas =
    [
        VincularTitulo, BaixarParcial,
        CreditoProximoTitulo, Devolver,
        CancelarBaixa, Confirmar,
    ];

    // Motivos em que baixar o próprio título não faz
    // sentido: ele já está encerrado/baixado ou o
    // pagamento é duplicado dele — o caminho é
    // vincular a outro título, crédito ou devolução.
    private static readonly string[] SemBaixaParcial =
    [
        "titulo_ja_baixado", "titulo_cancelado",
        "titulo_renegociado", "contrato_cancelado",
        "pagamento_duplicado",
    ];

    public static bool Valida(string? acao) =>
        acao is not null && Todas.Contains(acao);

    /// <summary>
    /// Ações possíveis do item: só pendente resolve;
    /// sem valor pago não há dinheiro para baixar,
    /// creditar ou devolver — resta confirmar ciência
    /// (e cancelar a baixa, quando o fato aponta uma).
    /// Cancelar baixa só aparece quando o item carrega
    /// a baixa a cancelar; o papel de Administrador é
    /// conferido no endpoint (D7, igual ao estorno).
    /// </summary>
    public static IReadOnlyList<string> Possiveis(
        ItemFilaConciliacaoResult item)
    {
        if (item.Estado != "pendente")
            return [];

        var acoes = new List<string>();
        if (item.ValorPagoCentavos is > 0)
        {
            acoes.Add(VincularTitulo);
            if (!SemBaixaParcial.Contains(item.Motivo))
                acoes.Add(BaixarParcial);
            acoes.Add(CreditoProximoTitulo);
            acoes.Add(Devolver);
        }
        if (item.BaixaId is not null)
            acoes.Add(CancelarBaixa);
        if (item.ValorPagoCentavos is null or 0
            || item.Motivo.StartsWith(
                "estorno", StringComparison.Ordinal))
            acoes.Add(Confirmar);
        return acoes;
    }

    public static ItemFilaConciliacaoResult ComAcoes(
        ItemFilaConciliacaoResult item) =>
        item with { AcoesPossiveis = Possiveis(item) };
}

/// <summary>
/// Lista da fila de conciliação (tarefa 4.7): Leitor
/// consulta, módulo desligado responde como
/// indisponível sem vazar dado (D7).
/// </summary>
public sealed class ListarConciliacaoHandler
{
    private readonly IContratoRepository _repo;
    private readonly IFilaConciliacaoRepository _fila;

    public ListarConciliacaoHandler(
        IContratoRepository repo,
        IFilaConciliacaoRepository fila)
    {
        _repo = repo;
        _fila = fila;
    }

    public async Task<ListarConciliacaoResult> HandleAsync(
        Guid idCliente, string? estado,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new ListarConciliacaoResult.ModuloInativo();

        var filtro = estado switch
        {
            "resolvida" => "resolvida",
            "todas" => "todas",
            _ => "pendente",
        };
        var itens = await _fila.ListarAsync(
            idCliente, filtro, ct);
        return new ListarConciliacaoResult.Sucesso(
            itens.Select(AcoesConciliacao.ComAcoes).ToList());
    }
}

public abstract record ListarConciliacaoResult
{
    private ListarConciliacaoResult() { }
    public sealed record Sucesso(
        IReadOnlyList<ItemFilaConciliacaoResult> Itens)
        : ListarConciliacaoResult;
    public sealed record ModuloInativo
        : ListarConciliacaoResult;
}

/// <summary>
/// Resolução manual de um item da fila (tarefa 4.7).
/// Tudo numa transação: trava do item, efeito
/// (baixa parcial/vinculada pelo mesmo caminho da
/// baixa manual com decomposição E3, crédito do
/// contrato A6, estorno da baixa apontada, ou só o
/// registro de devolução/confirmação), marcação do
/// item e trilha de quem/quando/motivo. Repetir a
/// resolução não duplica efeito: item resolvido não
/// resolve de novo e a transação do provedor não
/// baixa duas vezes no mesmo título (índice da
/// V012/V029). Baixa parcial não estende a vigência —
/// ela deriva dos títulos quitados, e parcial não
/// quita; quitar estende exatamente um período,
/// igual à baixa manual e à automática. A plataforma
/// nunca movimenta dinheiro: "devolver" registra que
/// o vendedor devolveu/devolverá na conta dele (G6).
/// </summary>
public sealed class ResolverConciliacaoHandler
{
    private readonly IContratoRepository _repo;
    private readonly IFilaConciliacaoRepository _fila;
    private readonly IConciliacaoPixRepository _conciliacao;
    private readonly IUnitOfWork _uow;
    private readonly CobrancaPixService? _cobrancasPix;

    public ResolverConciliacaoHandler(
        IContratoRepository repo,
        IFilaConciliacaoRepository fila,
        IConciliacaoPixRepository conciliacao,
        IUnitOfWork uow,
        CobrancaPixService? cobrancasPix = null)
    {
        _repo = repo;
        _fila = fila;
        _conciliacao = conciliacao;
        _uow = uow;
        _cobrancasPix = cobrancasPix;
    }

    public async Task<ResolverConciliacaoResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid itemId,
        string? acao, Guid? tituloId, string? motivo,
        CancellationToken ct = default)
    {
        if (!AcoesConciliacao.Valida(acao))
            return Invalido("Ação de conciliação inválida.");
        if (string.IsNullOrWhiteSpace(motivo))
            return Invalido(
                "Informe o motivo da resolução para a trilha.");
        var motivoLimpo = motivo.Trim();
        if (motivoLimpo.Length > 500)
            return Invalido(
                "Motivo da resolução deve ter no máximo " +
                "500 caracteres.");
        if (acao == AcoesConciliacao.VincularTitulo
            && tituloId is null)
            return Invalido(
                "Escolha o título certo para vincular " +
                "o pagamento.");

        if (!await _repo.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new ResolverConciliacaoResult
                .ModuloInativo();

        var item = await _fila.BuscarAsync(
            idCliente, itemId, ct);
        if (item is null)
            return new ResolverConciliacaoResult
                .NaoEncontrado();
        if (item.Estado != "pendente")
            return Invalido(
                "Este item já foi resolvido e está no " +
                "histórico; resolver de novo não duplica " +
                "efeito.");
        if (!AcoesConciliacao.Possiveis(item)
                .Contains(acao!))
            return Invalido(
                "Esta ação não se aplica a esta " +
                "divergência.");

        // Validações de leitura antes de abrir a
        // transação (mesmo padrão da baixa manual): o
        // efeito em si relê o essencial travado.
        TituloResult? tituloAlvo = null;
        ContratoDetalheResult? contratoAlvo = null;
        ComposicaoDevido? composicao = null;
        var hoje = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        if (acao is AcoesConciliacao.BaixarParcial
            or AcoesConciliacao.VincularTitulo)
        {
            var alvoId = acao
                    == AcoesConciliacao.VincularTitulo
                ? tituloId!.Value
                : item.TituloId;
            tituloAlvo = await _repo
                .BuscarTituloDoVendedorAsync(
                    idCliente, alvoId, ct);
            if (tituloAlvo is null)
                return new ResolverConciliacaoResult
                    .NaoEncontrado();
            if (tituloAlvo.Status == "cancelado")
                return Invalido(
                    "Título cancelado não aceita baixa.");
            if (tituloAlvo.Status == "renegociado")
                return Invalido(
                    "Título renegociado não aceita baixa: " +
                    "vincule ao título do acordo.");
            if (tituloAlvo.Status == "baixado")
                return Invalido(
                    "Título já baixado não aceita outra " +
                    "baixa deste pagamento.");
            contratoAlvo = await _repo.BuscarPorIdAsync(
                idCliente, tituloAlvo.ContratoId, ct);
            if (contratoAlvo is null)
                return new ResolverConciliacaoResult
                    .NaoEncontrado();
            if (contratoAlvo.Status == "cancelado")
                return Invalido(
                    "Contrato cancelado não aceita baixa: " +
                    "registre crédito em outro contrato " +
                    "não é possível — devolva o valor.");
            var dadosEncargos = await _repo
                .ObterDadosEncargosTituloAsync(
                    idCliente, tituloAlvo.Id, ct);
            if (dadosEncargos is null)
                return new ResolverConciliacaoResult
                    .NaoEncontrado();
            composicao = EncargosAtraso.Calcular(
                dadosEncargos.ValorCentavos,
                dadosEncargos.Vencimento,
                hoje,
                new ConfiguracaoEncargos(
                    dadosEncargos.MultaPercentual,
                    dadosEncargos.JurosMensalPercentual),
                dadosEncargos.Lancamentos);
            if (item.ValorPagoCentavos!.Value
                > composicao.TotalDevidoCentavos)
                return Invalido(
                    $"Valor pago ({RecalculoVigencia.FormatarReais(item.ValorPagoCentavos.Value)}) " +
                    $"acima do saldo devido do título " +
                    $"{tituloAlvo.Numero} " +
                    $"({RecalculoVigencia.FormatarReais(composicao.TotalDevidoCentavos)}). " +
                    "Excedente não vira baixa: registre " +
                    "crédito para o título seguinte ou " +
                    "devolva.");
        }

        BaixaResult? baixaCancelar = null;
        ContratoDetalheResult? contratoItem = null;
        if (acao == AcoesConciliacao.CancelarBaixa)
        {
            baixaCancelar = await _repo
                .BuscarBaixaDoVendedorAsync(
                    idCliente, item.BaixaId!.Value, ct);
            if (baixaCancelar is null
                || baixaCancelar.Tipo != "baixa")
                return Invalido(
                    "A baixa apontada por este item não " +
                    "existe mais para cancelar.");
            var lancamentos = await _repo
                .ListarBaixasDoTituloAsync(
                    idCliente, baixaCancelar.TituloId, ct);
            var jaEstornado = lancamentos
                .Where(l => l.Tipo == "estorno"
                            && l.EstornoDeId
                                == baixaCancelar.Id)
                .Sum(l => -l.ValorCentavos);
            if (jaEstornado >= baixaCancelar.ValorCentavos)
                return Invalido(
                    "Esta baixa já foi estornada.");
            contratoItem = await _repo.BuscarPorIdAsync(
                idCliente, item.ContratoId, ct);
            if (contratoItem is null)
                return new ResolverConciliacaoResult
                    .NaoEncontrado();
            if (contratoItem.Status == "cancelado")
                return Invalido(
                    "Contrato cancelado não aceita " +
                    "estorno pelo fluxo financeiro.");
        }

        Guid? baixaResolucaoId = null;
        Guid? tituloResolucaoId = null;
        var quitou = false;
        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var travado = await _fila.TravarAsync(
                _uow.Connection, _uow.Transaction,
                idCliente, itemId, ct);
            if (travado is null
                || travado.Estado != "pendente")
            {
                await _uow.RollbackAsync(ct);
                return Invalido(
                    "Este item já foi resolvido e está " +
                    "no histórico; resolver de novo não " +
                    "duplica efeito.");
            }
            item = travado;

            switch (acao)
            {
                case AcoesConciliacao.BaixarParcial:
                case AcoesConciliacao.VincularTitulo:
                {
                    if (item.IdTransacaoProvedor is { } tx)
                    {
                        var existente = await _conciliacao
                            .BuscarBaixaPorTransacaoAsync(
                                _uow.Connection,
                                _uow.Transaction,
                                tituloAlvo!.Id, tx, ct);
                        if (existente is not null)
                        {
                            await _uow.RollbackAsync(ct);
                            return Invalido(
                                "Esta transação já baixou " +
                                "este título; nenhuma " +
                                "segunda baixa foi gravada.");
                        }
                    }
                    var valor = item.ValorPagoCentavos!.Value;
                    var decomposicao = EncargosAtraso
                        .Decompor(valor, composicao!);
                    quitou = valor
                        == composicao!.TotalDevidoCentavos;
                    baixaResolucaoId = await _repo
                        .InserirBaixaAsync(
                            _uow.Connection,
                            _uow.Transaction,
                            tituloAlvo!.Id, "baixa", valor,
                            hoje, "pix_automatico", "manual",
                            $"Conciliação manual: {motivoLimpo}",
                            idUsuario, estornoDeId: null,
                            decomposicao.JurosCentavos,
                            decomposicao.MultaCentavos,
                            decomposicao.PrincipalCentavos,
                            item.IdTransacaoProvedor, 0, ct);
                    tituloResolucaoId = tituloAlvo.Id;
                    await _repo.InserirEventoTrilhaTituloAsync(
                        _uow.Connection, _uow.Transaction,
                        contratoAlvo!.Id, tituloAlvo.Id,
                        "baixa",
                        $"Baixa de {RecalculoVigencia.FormatarReais(valor)} " +
                        $"registrada no título {tituloAlvo.Numero} " +
                        "pela conciliação manual do Pix" +
                        (quitou
                            ? " (quitou o título)."
                            : " (parcial: saldo mantido, " +
                              "vigência não estende).") +
                        $" Motivo: {motivoLimpo}",
                        idUsuario,
                        DadosResolucao(item, acao,
                            motivoLimpo, baixaResolucaoId,
                            tituloResolucaoId, quitou),
                        ct);
                    if (quitou)
                    {
                        await _repo
                            .InserirEventoTrilhaTituloAsync(
                                _uow.Connection,
                                _uow.Transaction,
                                contratoAlvo.Id,
                                tituloAlvo.Id, "quitacao",
                                $"Título {tituloAlvo.Numero} " +
                                "quitado pela conciliação " +
                                "manual.",
                                idUsuario,
                                DadosResolucao(item, acao,
                                    motivoLimpo,
                                    baixaResolucaoId,
                                    tituloResolucaoId,
                                    quitou),
                                ct);
                    }
                    await RecalculoVigencia
                        .EncerrarConfirmacaoSeBaixaReverteuAsync(
                            _repo, _uow, idCliente,
                            contratoAlvo.Id,
                            baixaResolucaoId.Value,
                            idUsuario, "vendedor", ct);
                    await RecalculoVigencia.RecalcularAsync(
                        _repo, _uow, contratoAlvo,
                        idUsuario, ct);
                    break;
                }
                case AcoesConciliacao.CreditoProximoTitulo:
                {
                    var valor = item.ValorPagoCentavos!.Value;
                    await _fila.InserirCreditoAsync(
                        _uow.Connection, _uow.Transaction,
                        idCliente, item.ContratoId, item.Id,
                        valor, item.IdTransacaoProvedor,
                        idUsuario, ct);
                    await _repo.InserirEventoTrilhaTituloAsync(
                        _uow.Connection, _uow.Transaction,
                        item.ContratoId, item.TituloId,
                        "credito_registrado",
                        $"Crédito de {RecalculoVigencia.FormatarReais(valor)} " +
                        "registrado no contrato pela " +
                        "conciliação manual: abate o " +
                        "próximo título quando ele nascer. " +
                        $"Motivo: {motivoLimpo}",
                        idUsuario,
                        DadosResolucao(item, acao,
                            motivoLimpo, null, null, false),
                        ct);
                    break;
                }
                case AcoesConciliacao.CancelarBaixa:
                {
                    baixaResolucaoId = await _repo
                        .InserirBaixaAsync(
                            _uow.Connection,
                            _uow.Transaction,
                            baixaCancelar!.TituloId,
                            "estorno",
                            -baixaCancelar.ValorCentavos,
                            hoje,
                            baixaCancelar.FormaRecebimento,
                            "manual",
                            $"Conciliação manual: {motivoLimpo}",
                            idUsuario,
                            estornoDeId: baixaCancelar.Id,
                            baixaCancelar.ValorJurosCentavos,
                            baixaCancelar.ValorMultaCentavos,
                            baixaCancelar
                                .ValorPrincipalCentavos,
                            baixaCancelar
                                .IdTransacaoProvedor,
                            baixaCancelar
                                .DiferencaToleranciaCentavos,
                            ct);
                    tituloResolucaoId =
                        baixaCancelar.TituloId;
                    await _repo.InserirEventoTrilhaTituloAsync(
                        _uow.Connection, _uow.Transaction,
                        item.ContratoId,
                        baixaCancelar.TituloId, "estorno",
                        $"Estorno de {RecalculoVigencia.FormatarReais(baixaCancelar.ValorCentavos)} " +
                        "pela conciliação manual " +
                        "(cancelar a baixa). " +
                        $"Motivo: {motivoLimpo}",
                        idUsuario,
                        DadosResolucao(item, acao,
                            motivoLimpo, baixaResolucaoId,
                            tituloResolucaoId, false),
                        ct);
                    await RecalculoVigencia.RecalcularAsync(
                        _repo, _uow, contratoItem!,
                        idUsuario, ct);
                    break;
                }
                default:
                    // Devolver/confirmar: só o registro.
                    // A plataforma nunca movimenta
                    // dinheiro (G6) — quem devolve é o
                    // vendedor, na conta dele.
                    break;
            }

            var marcou = await _fila.MarcarResolvidoAsync(
                _uow.Connection, _uow.Transaction,
                item.Id, acao!, motivoLimpo, idUsuario,
                tituloResolucaoId, baixaResolucaoId, ct);
            if (!marcou)
            {
                await _uow.RollbackAsync(ct);
                return Invalido(
                    "Este item já foi resolvido e está " +
                    "no histórico; resolver de novo não " +
                    "duplica efeito.");
            }

            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction,
                item.ContratoId, item.TituloId,
                "divergencia_resolvida",
                DescricaoResolucao(item, acao!, motivoLimpo),
                idUsuario,
                DadosResolucao(item, acao, motivoLimpo,
                    baixaResolucaoId, tituloResolucaoId,
                    quitou),
                ct);

            await _uow.CommitAsync(ct);
        }
        catch (BaixaRejeitadaException ex)
        {
            await _uow.RollbackAsync(ct);
            return Invalido(ex.Message);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        // Quitação cancela a cobrança Pix pendente do
        // título (4.3, G1), igual à baixa manual —
        // passo separado, falha do provedor não desfaz
        // a resolução.
        if (quitou && _cobrancasPix is not null
            && tituloAlvo is not null)
        {
            await _cobrancasPix.SincronizarTituloAsync(
                idCliente, tituloAlvo.Id, hoje, idUsuario,
                origemAutomatica: false, ct);
        }

        var resolvido = await _fila.BuscarAsync(
            idCliente, itemId, ct);
        return new ResolverConciliacaoResult.Sucesso(
            AcoesConciliacao.ComAcoes(resolvido!));
    }

    private static ResolverConciliacaoResult.Invalido Invalido(
        string erro) =>
        new ResolverConciliacaoResult.Invalido([erro]);

    private static string DescricaoResolucao(
        ItemFilaConciliacaoResult item, string acao,
        string motivo)
    {
        var valor = item.ValorPagoCentavos is { } pago
            ? RecalculoVigencia.FormatarReais(pago)
            : "sem valor pago";
        var oQue = acao switch
        {
            AcoesConciliacao.VincularTitulo =>
                "vinculado ao título certo",
            AcoesConciliacao.BaixarParcial =>
                "baixado no título, saldo mantido se " +
                "parcial",
            AcoesConciliacao.CreditoProximoTitulo =>
                "virado crédito para o próximo título " +
                "do contrato",
            AcoesConciliacao.Devolver =>
                "marcado como devolvido pelo vendedor " +
                "(a plataforma não movimenta dinheiro)",
            AcoesConciliacao.CancelarBaixa =>
                "baixa cancelada por estorno",
            _ => "confirmado pelo vendedor",
        };
        return $"Divergência de conciliação ({item.Motivo}, " +
               $"{valor}) resolvida: {oQue}. " +
               $"Motivo: {motivo}";
    }

    private static string DadosResolucao(
        ItemFilaConciliacaoResult item, string? acao,
        string motivo, Guid? baixaId, Guid? tituloId,
        bool quitou) =>
        JsonSerializer.Serialize(new
        {
            ItemFilaId = item.Id,
            item.Motivo,
            Acao = acao,
            MotivoResolucao = motivo,
            item.ValorEsperadoCentavos,
            item.ValorPagoCentavos,
            item.IdTransacaoProvedor,
            item.Ambiente,
            BaixaResolucaoId = baixaId,
            TituloResolucaoId = tituloId,
            Quitou = quitou,
        });
}

public abstract record ResolverConciliacaoResult
{
    private ResolverConciliacaoResult() { }
    public sealed record Sucesso(
        ItemFilaConciliacaoResult Item)
        : ResolverConciliacaoResult;
    public sealed record Invalido(
        IReadOnlyList<string> Erros)
        : ResolverConciliacaoResult;
    public sealed record NaoEncontrado
        : ResolverConciliacaoResult;
    public sealed record ModuloInativo
        : ResolverConciliacaoResult;
}

/// <summary>
/// Aplicação do crédito do contrato (tarefa 4.7,
/// ponto A6): quando o próximo título de período
/// nasce — botão manual (D3) ou job automático (F1)
/// — os créditos pendentes do contrato abatem o
/// título na mesma transação da geração, do mais
/// antigo ao mais novo, com baixa e trilha no título.
/// Crédito que quita estende a vigência pelo recálculo
/// de sempre; parcial mantém o saldo e não estende.
/// Excedente continua pendente no mesmo contrato para
/// o título seguinte — nunca vira saldo livre para
/// outro título/contrato/cliente (sem conta-corrente).
/// Título de renegociação e parcela avulsa de
/// quantidade não recebem crédito: é o próximo título
/// do período.
/// </summary>
public static class CreditoContrato
{
    public static async Task<long> AplicarPendentesAsync(
        IContratoRepository repo,
        IFilaConciliacaoRepository fila,
        IUnitOfWork uow,
        Guid idCliente,
        ContratoDetalheResult contrato,
        Titulo tituloNovo,
        Guid? atorUsuarioId,
        string origem,
        CancellationToken ct)
    {
        if (tituloNovo.Tipo != "periodo")
            return 0;

        var creditos = await fila
            .TravarCreditosPendentesAsync(
                uow.Connection, uow.Transaction,
                contrato.Id, ct);
        if (creditos.Count == 0)
            return 0;

        var hoje = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        var saldo = tituloNovo.ValorCentavos;
        long aplicadoTotal = 0;
        Guid? ultimaBaixaId = null;
        foreach (var credito in creditos)
        {
            if (saldo <= 0)
                break;
            var disponivel = credito.ValorCentavos
                - credito.ValorAplicadoCentavos;
            var aplicar = Math.Min(disponivel, saldo);
            if (aplicar <= 0)
                continue;

            // Título recém-nascido: o crédito abate
            // principal (encargos só existem depois do
            // vencimento, sobre o saldo que restar).
            var baixaId = await repo.InserirBaixaAsync(
                uow.Connection, uow.Transaction,
                tituloNovo.Id, "baixa", aplicar, hoje,
                "pix_automatico",
                origem == "automática"
                    ? "automatica"
                    : "manual",
                "Crédito da conciliação manual abatido " +
                "neste título.",
                atorUsuarioId, estornoDeId: null,
                valorJurosCentavos: 0,
                valorMultaCentavos: 0,
                valorPrincipalCentavos: aplicar,
                credito.IdTransacaoProvedor, 0, ct);
            await fila.RegistrarAplicacaoCreditoAsync(
                uow.Connection, uow.Transaction,
                credito.Id, aplicar, tituloNovo.Id,
                baixaId, ct);

            saldo -= aplicar;
            aplicadoTotal += aplicar;
            ultimaBaixaId = baixaId;

            var dados = JsonSerializer.Serialize(new
            {
                CreditoId = credito.Id,
                credito.FilaConciliacaoId,
                ValorCreditoCentavos =
                    credito.ValorCentavos,
                ValorAplicadoCentavos = aplicar,
                SaldoTituloAposCentavos = saldo,
                Origem = origem,
                DataAplicacao = hoje.ToString(
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture),
            });
            var descricao =
                $"Crédito de {RecalculoVigencia.FormatarReais(aplicar)} " +
                $"da conciliação manual abatido no título " +
                $"{tituloNovo.Numero}" +
                (saldo == 0
                    ? " (quitou o título)."
                    : $"; saldo restante de {RecalculoVigencia.FormatarReais(saldo)}.");
            if (origem == "automática")
            {
                await repo.InserirEventoTrilhaTituloAsync(
                    uow.Connection, uow.Transaction,
                    contrato.Id, tituloNovo.Id,
                    "credito_aplicado", descricao,
                    atorUsuarioId, dados, "sistema", ct);
            }
            else
            {
                await repo.InserirEventoTrilhaTituloAsync(
                    uow.Connection, uow.Transaction,
                    contrato.Id, tituloNovo.Id,
                    "credito_aplicado", descricao,
                    atorUsuarioId, dados, ct);
            }
        }

        if (aplicadoTotal == 0)
            return 0;

        if (saldo == 0)
        {
            await repo.InserirEventoTrilhaTituloAsync(
                uow.Connection, uow.Transaction,
                contrato.Id, tituloNovo.Id, "quitacao",
                $"Título {tituloNovo.Numero} quitado " +
                "pelo crédito da conciliação manual.",
                atorUsuarioId, null,
                origem == "automática"
                    ? "sistema"
                    : "vendedor",
                ct);
        }

        await RecalculoVigencia
            .EncerrarConfirmacaoSeBaixaReverteuAsync(
                repo, uow, idCliente, contrato.Id,
                ultimaBaixaId!.Value, atorUsuarioId,
                origem == "automática"
                    ? "sistema"
                    : "vendedor",
                ct);
        await RecalculoVigencia.RecalcularAsync(
            repo, uow, contrato, atorUsuarioId, ct);
        return aplicadoTotal;
    }
}
