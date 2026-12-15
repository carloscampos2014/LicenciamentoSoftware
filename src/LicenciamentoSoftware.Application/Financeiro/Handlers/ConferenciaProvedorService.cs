using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo de uma rodada da conferência periódica
/// (tarefa 4.6): candidatas varridas, consultadas no
/// provedor, baixas e reversões automáticas, itens de
/// fila, encerradas no provedor, sem pagamento e
/// falhas isoladas — a falha de um vendedor/provedor
/// não bloqueia os outros (G4).
/// </summary>
public sealed record ConferenciaProvedorRodadaResultado(
    int Candidatas,
    int Consultadas,
    int Baixas,
    int Reversoes,
    int Fila,
    int Encerradas,
    int SemPagamento,
    int Falhas);

/// <summary>
/// Resultado do botão "consultar agora" (tarefa 4.6,
/// decisão G4): o estado da cobrança depois da
/// consulta, o resultado gravado no evento e a
/// descrição para a tela. Módulo desligado ou fatura
/// de outro vendedor responde não encontrada, sem
/// vazar dado (D7); falha do provedor volta como
/// erro traduzido, sem efeito.
/// </summary>
public abstract record ConsultarCobrancaPixResult
{
    private ConsultarCobrancaPixResult() { }

    public sealed record Sucesso(
        string EstadoCobranca,
        string Resultado,
        string Descricao)
        : ConsultarCobrancaPixResult;

    public sealed record NaoEncontrada
        : ConsultarCobrancaPixResult;

    public sealed record Falhou(string Erro)
        : ConsultarCobrancaPixResult;
}

/// <summary>
/// Conferência periódica com o provedor (Fase 4,
/// tarefa 4.6, issue #301; decisão G4 fechada por
/// Carlos em 15/12/2026). É a reserva do webhook: se
/// o aviso se perdeu (deploy, queda, URL errada no
/// painel do vendedor) ou a consulta do webhook
/// falhou, a rodada diária pergunta ao provedor e
/// concilia pela MESMA rotina da baixa automática
/// (4.5) — tolerância de R$ 1,00 (G5), reversão de
/// estorno (G6) e fila são idênticas, sem segundo
/// caminho. O botão "consultar agora" da tela de
/// faturas chama a mesma consulta para uma cobrança.
///
/// Exemplo: cliente paga R$ 270,00 no dia 10 com o
/// webhook desligado; a conferência da madrugada do
/// dia 11 encontra a cobrança paga, baixa o título,
/// estende a vigência em 1 período e registra o
/// evento como conferência. Rodar de novo não
/// duplica: a trava é a mesma da 4.5 (linha travada,
/// baixa da mesma transação, índice único).
///
/// Quem entra na rodada (cobranças recentes com id
/// no provedor, em lotes por cursor, VM de 951 MB):
/// pendente com validade de até 30 dias atrás
/// (pagamento sem webhook e expiração sem pagamento,
/// G1); expirada/cancelada de até 30 dias atrás sem
/// item de fila do fato (pagamento que chegou depois
/// do encerramento vai para a fila, nunca baixa
/// direto); paga/divergente atualizada há até 90
/// dias (janela de detecção de estorno, G6). Fora da
/// janela não se consulta de novo — cobrança antiga
/// encerrada não vira varredura eterna.
///
/// A consulta usa a credencial do ambiente gravado
/// na cobrança (G7), nunca a do ambiente ativo de
/// hoje. Sem credencial daquele ambiente, a cobrança
/// é pulada como falha isolada e a rodada continua.
/// Cada consulta grava um evento do provedor com
/// tipo conferência/consulta manual e assinatura
/// não aplicável (false): é a auditoria da reserva,
/// no mesmo lugar do webhook. A trilha do título só
/// ganha linha quando algo aconteceu (baixa,
/// reversão, fila, encerramento) ou quando o
/// vendedor clicou em consultar — "segue pendente"
/// todo dia não vira ruído na trilha.
/// </summary>
public sealed class ConferenciaProvedorService
{
    // Janelas da rodada: pagamento perdido se procura
    // por 30 dias depois da validade; estorno, por 90
    // dias depois da última atualização da cobrança.
    internal const int JanelaPagamentoDias = 30;
    internal const int JanelaEstornoDias = 90;

    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly ICobrancaPixRepository _cobrancas;
    private readonly IEventoProvedorRepository _eventos;
    private readonly IProtetorCredencialProvedor _protetor;
    private readonly IProvedorPix _provedor;
    private readonly IConciliacaoPixService _conciliacao;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<ConferenciaProvedorService> _logger;
    private readonly int _tamanhoLote;

    private static readonly Action<ILogger, Guid, string, Exception?>
        _logFalhaCobranca =
            LoggerMessage.Define<Guid, string>(
                LogLevel.Error,
                new EventId(1, "ConferenciaProvedor_FalhaCobranca"),
                "[ConferenciaProvedor] Falha na cobrança {CobrancaId}: {Motivo}");

    public ConferenciaProvedorService(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        ICobrancaPixRepository cobrancas,
        IEventoProvedorRepository eventos,
        IProtetorCredencialProvedor protetor,
        IProvedorPix provedor,
        IConciliacaoPixService conciliacao,
        Func<IUnitOfWork> uowFactory,
        ILogger<ConferenciaProvedorService> logger,
        int tamanhoLote = 100)
    {
        if (tamanhoLote < 1)
            throw new ArgumentOutOfRangeException(
                nameof(tamanhoLote),
                "Lote deve ter ao menos 1 cobrança.");
        _contratos = contratos;
        _credenciais = credenciais;
        _cobrancas = cobrancas;
        _eventos = eventos;
        _protetor = protetor;
        _provedor = provedor;
        _conciliacao = conciliacao;
        _uowFactory = uowFactory;
        _logger = logger;
        _tamanhoLote = tamanhoLote;
    }

    /// <summary>
    /// Rodada do job diário (G4): consulta as
    /// cobranças recentes de todos os vendedores em
    /// lotes por cursor e concilia o que o webhook
    /// não trouxe. Falha isolada fica no resumo e no
    /// log; o lote continua e amanhã tenta de novo.
    /// </summary>
    public async Task<ConferenciaProvedorRodadaResultado>
        ExecutarAsync(
            DateTime dataReferencia,
            CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var candidatas = 0;
        var consultadas = 0;
        var baixas = 0;
        var reversoes = 0;
        var fila = 0;
        var encerradas = 0;
        var semPagamento = 0;
        var falhas = 0;
        Guid? cursor = null;

        while (true)
        {
            var lote = await _cobrancas
                .ListarParaConferenciaAsync(
                    referencia, cursor, _tamanhoLote, ct);
            if (lote.Count == 0)
                break;

            foreach (var cobranca in lote)
            {
                ct.ThrowIfCancellationRequested();
                candidatas++;
                try
                {
                    var resultado = await ConsultarAsync(
                        cobranca, "conferencia_periodica",
                        atorUsuarioId: null, ct);
                    if (resultado is null)
                    {
                        falhas++;
                        continue;
                    }
                    consultadas++;
                    switch (resultado.Decisao)
                    {
                        case DecisaoConciliacaoPix
                            .BaixaAutomatica:
                            baixas++;
                            break;
                        case DecisaoConciliacaoPix
                            .BaixaRevertida:
                            reversoes++;
                            break;
                        case DecisaoConciliacaoPix.Fila:
                            fila++;
                            break;
                        default:
                            if (resultado.ResultadoEvento
                                is "expirada" or "cancelada")
                                encerradas++;
                            else
                                semPagamento++;
                            break;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    falhas++;
                    _logFalhaCobranca(
                        _logger, cobranca.Id, ex.Message, ex);
                }
            }

            cursor = lote[^1].Id;
            if (lote.Count < _tamanhoLote)
                break;
        }

        return new ConferenciaProvedorRodadaResultado(
            candidatas, consultadas, baixas, reversoes,
            fila, encerradas, semPagamento, falhas);
    }

    /// <summary>
    /// Botão "consultar agora" (G4): força a consulta
    /// da cobrança da fatura do vendedor e concilia
    /// na hora, pela mesma rotina da rodada e do
    /// webhook. Quem pode clicar é o OperadorCliente
    /// (é quem dá baixa, D7) — a trava de papel é do
    /// controller; aqui, módulo desligado, fatura de
    /// outro vendedor ou sem cobrança Pix respondem
    /// não encontrada.
    /// </summary>
    public async Task<ConsultarCobrancaPixResult>
        ConsultarAgoraAsync(
            Guid idCliente, Guid? idUsuario,
            Guid faturaId, CancellationToken ct = default)
    {
        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return new ConsultarCobrancaPixResult
                .NaoEncontrada();

        var cobranca = await _cobrancas
            .BuscarPorFaturaAsync(idCliente, faturaId, ct);
        if (cobranca?.IdProvedor is null)
            return new ConsultarCobrancaPixResult
                .NaoEncontrada();

        var resultado = await ConsultarAsync(
            cobranca, "consulta_manual", idUsuario, ct);
        if (resultado is null)
        {
            return new ConsultarCobrancaPixResult.Falhou(
                "Não foi possível consultar o provedor " +
                "agora (credencial ausente ou provedor " +
                "indisponível). Nenhum estado mudou; a " +
                "conferência diária tenta de novo.");
        }

        var atualizada = await _cobrancas
            .BuscarPorFaturaAsync(idCliente, faturaId, ct);
        return new ConsultarCobrancaPixResult.Sucesso(
            atualizada?.Estado ?? cobranca.Estado,
            resultado.ResultadoEvento,
            resultado.Descricao);
    }

    // Consulta uma cobrança no provedor e concilia na
    // mesma transação do evento gravado — o mesmo
    // desenho do webhook (4.4/4.5), mudando só a
    // fonte. Devolve nulo quando nem consultar deu
    // (sem credencial do ambiente ou provedor fora):
    // o evento de consulta falhada fica gravado e a
    // próxima rodada tenta de novo.
    private async Task<ResultadoConciliacaoPix?>
        ConsultarAsync(
            LinhaCobrancaPix cobranca, string fonte,
            Guid? atorUsuarioId, CancellationToken ct)
    {
        var credencial = await CredencialDeAsync(
            cobranca, ct);
        if (credencial is null
            || cobranca.IdProvedor is null)
        {
            await GravarConsultaFalhouAsync(
                cobranca, fonte,
                "sem credencial do ambiente " +
                cobranca.Ambiente +
                " para consultar o provedor", ct);
            return null;
        }

        var consulta = await _provedor
            .ConsultarCobrancaAsync(
                credencial, cobranca.IdProvedor, ct);
        if (!consulta.Sucesso || consulta.Valor is null)
        {
            var motivo = consulta.Erro?.Mensagem
                ?? "provedor não devolveu a cobrança";
            await GravarConsultaFalhouAsync(
                cobranca, fonte, motivo, ct);
            return null;
        }

        var detalhe = consulta.Valor;
        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var eventoId = Guid.NewGuid();
            var insercao = await _eventos
                .InserirEventoAsync(
                    uow.Connection, uow.Transaction,
                    new NovoEventoProvedor(
                        eventoId, _provedor.Nome,
                        ChaveEvento(fonte, cobranca),
                        IdEventoProvedor: null,
                        cobranca.IdProvedor, fonte,
                        AssinaturaValida: false,
                        cobranca.IdCliente, cobranca.Id,
                        cobranca.Ambiente,
                        detalhe.Estado.ToString(),
                        detalhe.ValorCentavos,
                        detalhe.ValorPagoCentavos,
                        Limpar(detalhe.IdTransacao, 120),
                        "paga_aguardando_baixa",
                        Motivo: null),
                    ct);
            var conciliacao = await _conciliacao
                .ConciliarAsync(
                    uow,
                    new PedidoConciliacaoPix(
                        cobranca, detalhe,
                        insercao.EventoId, fonte),
                    ct);
            await _eventos.AtualizarResultadoEventoAsync(
                uow.Connection, uow.Transaction,
                insercao.EventoId,
                conciliacao.ResultadoEvento,
                Limpar(conciliacao.Motivo, 500), ct);

            // Trilha quando algo aconteceu ou quando o
            // vendedor clicou: a rodada diária de uma
            // cobrança que segue pendente não polui a
            // trilha do título (o evento fica gravado).
            if (conciliacao.Decisao
                    != DecisaoConciliacaoPix.Nada
                || conciliacao.ResultadoEvento
                    is "expirada" or "cancelada"
                || fonte == "consulta_manual")
            {
                await _contratos
                    .InserirEventoTrilhaTituloAsync(
                        uow.Connection, uow.Transaction,
                        cobranca.ContratoId,
                        cobranca.TituloId,
                        "conferencia_provedor",
                        (fonte == "consulta_manual"
                            ? "Consulta manual ao provedor: "
                            : "Conferência periódica: ") +
                        conciliacao.Descricao,
                        atorUsuarioId,
                        JsonSerializer.Serialize(new
                        {
                            Origem = fonte
                                == "consulta_manual"
                                ? "manual"
                                : "automática",
                            Fonte = fonte,
                            EventoProvedorId =
                                insercao.EventoId,
                            Provedor = _provedor.Nome,
                            IdRecursoProvedor =
                                cobranca.IdProvedor,
                            Resultado =
                                conciliacao.ResultadoEvento,
                            conciliacao.Motivo,
                            EstadoProvedor =
                                detalhe.Estado.ToString(),
                            detalhe.ValorPagoCentavos,
                            IdTransacaoProvedor = Limpar(
                                detalhe.IdTransacao, 120),
                            CobrancaPixId = cobranca.Id,
                            cobranca.Referencia,
                            cobranca.Ambiente,
                            conciliacao.BaixaId,
                        }),
                        fonte == "consulta_manual"
                            ? "vendedor"
                            : "sistema",
                        ct);
            }
            await uow.CommitAsync(ct);
            return conciliacao;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    private async Task GravarConsultaFalhouAsync(
        LinhaCobrancaPix cobranca, string fonte,
        string motivo, CancellationToken ct)
    {
        _logFalhaCobranca(_logger, cobranca.Id, motivo, null);
        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _eventos.InserirEventoAsync(
                uow.Connection, uow.Transaction,
                new NovoEventoProvedor(
                    Guid.NewGuid(), _provedor.Nome,
                    ChaveEvento(fonte, cobranca),
                    IdEventoProvedor: null,
                    cobranca.IdProvedor, fonte,
                    AssinaturaValida: false,
                    cobranca.IdCliente, cobranca.Id,
                    cobranca.Ambiente,
                    EstadoProvedor: null,
                    ValorCobrancaProvedorCentavos: null,
                    ValorPagoCentavos: null,
                    IdTransacaoProvedor: null,
                    Resultado: "consulta_falhou",
                    Motivo: Limpar(motivo, 500)),
                ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    // Chave única por consulta: cada rodada/clique é
    // um evento novo na auditoria; quem barra efeito
    // duplicado é a conciliação (4.5), não a chave.
    private static string ChaveEvento(
        string fonte, LinhaCobrancaPix cobranca) =>
        "mercado_pago:" + fonte + ":" +
        cobranca.Id.ToString(
            "N", CultureInfo.InvariantCulture) + ":" +
        Guid.NewGuid().ToString(
            "N", CultureInfo.InvariantCulture);

    private async Task<CredencialProvedor?> CredencialDeAsync(
        LinhaCobrancaPix cobranca, CancellationToken ct)
    {
        if (!AmbienteProvedorTexto.TentarParse(
                cobranca.Ambiente, out var ambiente))
            return null;
        var linha = await _credenciais.BuscarAsync(
            cobranca.IdCliente, ambiente, ct);
        if (linha is null)
            return null;
        try
        {
            return new CredencialProvedor(
                ambiente,
                _protetor.Desproteger(
                    linha.AccessTokenProtegido),
                _protetor.Desproteger(
                    linha.SegredoWebhookProtegido));
        }
        catch (Exception ex)
            when (ex is not OperationCanceledException)
        {
            // Credencial ilegível (chave de proteção
            // trocada): trata como sem credencial, sem
            // vazar detalhe.
            return null;
        }
    }

    private static string? Limpar(string? texto, int maximo)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return null;
        var limpo = texto.Trim();
        return limpo.Length > maximo
            ? limpo[..maximo]
            : limpo;
    }
}
