using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo de uma rodada da geração automática (tarefa 3.1):
/// quantos contratos foram varridos, quantos títulos nasceram
/// e quantos contratos falharam isolados (o lote continua).
/// </summary>
public sealed record GeracaoAutomaticaTitulosResultado(
    int ContratosVarridos,
    int TitulosGerados,
    int Falhas);

/// <summary>
/// Geração automática do título do próximo período (Fase 3,
/// tarefa 3.1, issue #290; decisões F1/F2 fechadas em
/// 14/12/2026).
///
/// A automação é job da plataforma para TODOS os contratos do
/// módulo financeiro, sem interruptor do vendedor (F1 — a flag
/// do módulo continua valendo: vendedor com o módulo desligado
/// não entra). O vendedor só escolhe a antecedência gravada no
/// contrato, entre 10 e 5 dias (F2, 10 pré-selecionado).
///
/// Regra por contrato, na data de referência (America/Sao_Paulo,
/// E7 — quem calcula a data é o job; aqui ela entra pronta,
/// para o teste ser determinístico):
/// - um período por vez, só o seguinte ao último gerado, com
///   vencimento no dia do contrato (mês curto cai no último
///   dia, como no manual) e valor fotografado pelas regras da
///   Fase 1, com a redução pendente aplicada igual ao manual;
/// - gera quando faltam no máximo a antecedência escolhida
///   para o vencimento desse próximo título;
/// - nunca gera compra única, contrato cancelado/encerrado nem
///   período já existente — título gerado à mão pelo botão
///   (D3) é respeitado como está e não é duplicado nem
///   sobrescrito, e o período seguinte a ele não nasce
///   adiantado;
/// - inadimplência não bloqueia: título anterior vencido e
///   aberto não impede o próximo de nascer;
/// - contrato ainda sem nenhum título de período não entra:
///   o primeiro título segue a escolha D2 do vendedor
///   (automático ao salvar ou manual pelo botão) — o job cuida
///   dos seguintes;
/// - idempotente: rodar duas vezes no mesmo dia é no-op
///   (verificação do próximo período + unicidade
///   contrato/período no banco);
/// - falha em um contrato não derruba o lote: fica registrada
///   no log e no resumo, os demais geram, e o próximo dia
///   tenta de novo o que faltou.
///
/// A varredura é em lotes por cursor de id, sem carregar a
/// carteira inteira (VM com 951 MB). Cada contrato é uma
/// unidade de trabalho própria: título + redução pendente +
/// trilha com origem automática gravam na mesma transação.
/// </summary>
public sealed class GeracaoAutomaticaTitulosService
{
    private readonly IContratoRepository _repo;
    private readonly IFilaConciliacaoRepository? _fila;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<GeracaoAutomaticaTitulosService> _logger;
    private readonly int _tamanhoLote;

    private static readonly Action<ILogger, Guid, string, Exception?> _logFalhaContrato =
        LoggerMessage.Define<Guid, string>(LogLevel.Error,
            new EventId(1, "GeracaoAutomatica_FalhaContrato"),
            "[GeracaoAutomaticaTitulos] Falha no contrato {ContratoId}: {Motivo}");

    private static readonly Action<ILogger, Guid, int, string, Exception?> _logGerado =
        LoggerMessage.Define<Guid, int, string>(LogLevel.Information,
            new EventId(2, "GeracaoAutomatica_Gerado"),
            "[GeracaoAutomaticaTitulos] Contrato {ContratoId}: título {Numero} gerado automaticamente, vencimento {Vencimento}.");

    public GeracaoAutomaticaTitulosService(
        IContratoRepository repo,
        Func<IUnitOfWork> uowFactory,
        ILogger<GeracaoAutomaticaTitulosService> logger,
        int tamanhoLote = 100,
        IFilaConciliacaoRepository? fila = null)
    {
        _fila = fila;
        if (tamanhoLote < 1)
            throw new ArgumentOutOfRangeException(
                nameof(tamanhoLote), "Lote deve ter ao menos 1 contrato.");
        _repo = repo;
        _uowFactory = uowFactory;
        _logger = logger;
        _tamanhoLote = tamanhoLote;
    }

    public async Task<GeracaoAutomaticaTitulosResultado> ExecutarAsync(
        DateTime dataReferencia, CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var varridos = 0;
        var gerados = 0;
        var falhas = 0;
        Guid? cursor = null;

        while (true)
        {
            var lote = await _repo.ListarContratosGeracaoAutomaticaAsync(
                cursor, _tamanhoLote, ct);
            if (lote.Count == 0)
                break;

            foreach (var candidato in lote)
            {
                ct.ThrowIfCancellationRequested();
                varridos++;
                try
                {
                    if (await GerarSeDevidoAsync(candidato, referencia, ct))
                        gerados++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    falhas++;
                    _logFalhaContrato(
                        _logger, candidato.ContratoId, ex.Message, ex);
                }
            }

            cursor = lote[^1].ContratoId;
            if (lote.Count < _tamanhoLote)
                break;
        }

        return new GeracaoAutomaticaTitulosResultado(
            varridos, gerados, falhas);
    }

    /// <summary>
    /// Gera o próximo título de um contrato se ele já é devido
    /// na data de referência. Devolve true só quando um título
    /// novo foi gravado; não devido, já gerado à mão e corrida
    /// com outra geração devolvem false sem gravar nada.
    /// </summary>
    private async Task<bool> GerarSeDevidoAsync(
        ContratoGeracaoAutomaticaResult candidato,
        DateTime referencia, CancellationToken ct)
    {
        var contrato = await _repo.BuscarPorIdAsync(
            candidato.IdCliente, candidato.ContratoId, ct);
        if (contrato is null
            || contrato.Tipo != "assinatura"
            || contrato.Status is "cancelado" or "encerrado")
            return false;

        var existentes = await _repo.ListarTitulosDoContratoAsync(
            candidato.IdCliente, candidato.ContratoId, ct);

        // Sem título de período (nem acordo que cubra período),
        // o ciclo ainda não começou: o primeiro título é a
        // escolha D2 do vendedor, não do job.
        var temCobertura = existentes.Any(t =>
            (t.Tipo == "periodo"
                || (t.Tipo == "renegociacao" && t.Status != "cancelado"))
            && t.PeriodoInicio is not null
            && t.PeriodoFim is not null);
        if (!temCobertura)
            return false;

        // Redução pendente (1.5/D6) entra neste título, igual
        // ao botão manual: monta já fotografado com a
        // quantidade reduzida.
        var pendente = contrato.QuantidadePendente;
        var paraTitulo = ContratoParaTitulo.De(contrato);
        if (pendente is not null)
            paraTitulo = paraTitulo with { QuantidadeContratada = pendente.Value };

        var (titulos, erro) = GeracaoTitulos.MontarProximos(
            paraTitulo, existentes, vencimentoEscolhido: null);
        if (erro is not null)
            throw new InvalidOperationException(erro);
        if (titulos.Count != 1)
            return false;

        var titulo = titulos[0];
        // Ainda não é o momento: faltam mais dias que a
        // antecedência escolhida (10 ou 5, F2). Título já
        // gerado à mão empurra o próximo para o período
        // seguinte, cujo vencimento está longe — nada nasce
        // adiantado nem duplicado.
        if ((titulo.Vencimento.Date - referencia).Days
                > candidato.AntecedenciaGeracaoDias)
            return false;

        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            await GeracaoTitulos.AplicarReducaoPendenteAsync(
                _repo, uow, contrato, atorUsuarioId: null,
                "automática", ct);
            await GeracaoTitulos.InserirComTrilhaAsync(
                _repo, uow, titulos, atorUsuarioId: null,
                "automática", ct);

            // Crédito da conciliação manual (tarefa 4.7,
            // ponto A6) abate o título que nasceu, na
            // mesma transação, igual ao botão manual.
            if (_fila is not null)
            {
                await CreditoContrato.AplicarPendentesAsync(
                    _repo, _fila, uow,
                    candidato.IdCliente, contrato, titulo,
                    atorUsuarioId: null, "automática", ct);
            }
            await uow.CommitAsync(ct);
        }
        catch (TituloJaGeradoException)
        {
            // Corrida com o botão manual ou com outra rodada:
            // o período já existe, idempotência cumprida.
            await uow.RollbackAsync(ct);
            return false;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }

        _logGerado(_logger, contrato.Id, titulo.Numero,
            titulo.Vencimento.ToString(
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture),
            null);
        return true;
    }
}
