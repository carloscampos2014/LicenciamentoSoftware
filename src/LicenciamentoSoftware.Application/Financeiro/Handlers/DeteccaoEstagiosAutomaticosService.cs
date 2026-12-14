using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo de uma rodada da detecção automática dos estágios
/// 1 e 2 (tarefa 3.2): contratos varridos, transições para
/// vencido/tolerância registradas, retornos a a_vencer
/// registrados e falhas isoladas (o lote continua).
/// </summary>
public sealed record DeteccaoEstagiosAutomaticosResultado(
    int ContratosVarridos,
    int TransicoesRegistradas,
    int RetornosRegistrados,
    int Falhas);

/// <summary>
/// Detecção automática dos estágios 1 (vencido) e 2
/// (tolerância) da régua de inadimplência (Fase 3, tarefa
/// 3.2, issue #291; decisões F1/F7 fechadas em 14/12/2026).
///
/// Desde a E1 o estágio é calculado na leitura — vencido e
/// tolerância já "mudam sozinhos" e o efeito do estágio 2 já
/// vale desde a Fase 2. O que esta tarefa entrega é o que
/// faltava ao cálculo: o job diário detecta a transição para
/// 1 e 2, grava na trilha com origem automática e ator
/// sistema (spec 4.5) e deixa o marco de aviso registrado
/// para a tarefa 3.3 enviar — sem clique, sem confirmação,
/// nos dois modos da E2. Nenhum e-mail sai nesta tarefa e
/// nenhum efeito de validação muda.
///
/// Estágios 3, 4 e 5 seguem exatamente a E2, intocados:
/// modo manual aguarda a confirmação do vendedor, modo
/// automático aplica 3/4, cancelamento sempre confirma
/// (tarefa 2.6). A detecção não registra transição para
/// estágio duro nem confirma nada por ninguém.
///
/// A automação é job da plataforma para TODOS os contratos
/// do módulo financeiro, assinatura ou compra única, sem
/// interruptor do vendedor (F1 — a flag do módulo continua
/// valendo: vendedor com o módulo desligado não entra).
///
/// Regra por contrato, na data de referência
/// (America/Sao_Paulo, E7 — quem calcula a data é o job;
/// aqui ela entra pronta, para o teste ser determinístico):
/// - calculado 1 ou 2: registra a transição uma única vez
///   por episódio e título que manda, com o marco de aviso
///   ("vencido"/"tolerancia"), o próximo marco, a data em
///   que o estágio restritivo começa e a data do aviso
///   prévio em dia útil antes dele (F7: tenta em dia útil
///   antes do restritivo, antecipando fim de semana/feriado
///   — quem envia e registra sucesso/falha é a 3.3, e o
///   efeito não adia por falha de e-mail);
/// - pulo direto para 2 (job parado, contrato que nasce
///   vencido): registra só o estágio vigente, sem rajada
///   retroativa do estágio 1 — mesma leitura da 3.3 para
///   marcos de aviso;
/// - calculado 3 a 5: nada é registrado; se o job ficou
///   parado e o contrato já acordou em estágio duro, 1/2
///   não são registrados retroativamente;
/// - calculado 0 com episódio aberto: registra o retorno a
///   a_vencer, fechando o episódio — pagamento ou
///   renegociação que regulariza e depois atrasa de novo
///   (título novo, ou o mesmo reaberto por estorno) gera
///   transição nova, não é engolida pela antiga;
/// - idempotente: rodar duas vezes no mesmo dia é no-op
///   (a trilha é o registro; a gravação confere o episódio
///   sob trava por contrato).
///
/// A varredura é em lotes por cursor de id, sem carregar a
/// carteira inteira (VM com 951 MB). Cada contrato é uma
/// unidade de trabalho própria: a transição grava na sua
/// transação e falha isolada não derruba o lote.
/// </summary>
public sealed class DeteccaoEstagiosAutomaticosService
{
    private readonly IContratoRepository _repo;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<DeteccaoEstagiosAutomaticosService> _logger;
    private readonly int _tamanhoLote;

    private static readonly Action<ILogger, Guid, string, Exception?> _logFalhaContrato =
        LoggerMessage.Define<Guid, string>(LogLevel.Error,
            new EventId(1, "DeteccaoEstagios_FalhaContrato"),
            "[DeteccaoEstagios] Falha no contrato {ContratoId}: {Motivo}");

    private static readonly Action<ILogger, Guid, int, string, Exception?> _logTransicao =
        LoggerMessage.Define<Guid, int, string>(LogLevel.Information,
            new EventId(2, "DeteccaoEstagios_Transicao"),
            "[DeteccaoEstagios] Contrato {ContratoId}: transição automática para o estágio {Estagio} registrada, marco de aviso {MarcoAviso}.");

    private static readonly Action<ILogger, Guid, Exception?> _logRetorno =
        LoggerMessage.Define<Guid>(LogLevel.Information,
            new EventId(3, "DeteccaoEstagios_Retorno"),
            "[DeteccaoEstagios] Contrato {ContratoId}: retorno a a_vencer registrado, episódio de atraso fechado.");

    public DeteccaoEstagiosAutomaticosService(
        IContratoRepository repo,
        Func<IUnitOfWork> uowFactory,
        ILogger<DeteccaoEstagiosAutomaticosService> logger,
        int tamanhoLote = 100)
    {
        if (tamanhoLote < 1)
            throw new ArgumentOutOfRangeException(
                nameof(tamanhoLote), "Lote deve ter ao menos 1 contrato.");
        _repo = repo;
        _uowFactory = uowFactory;
        _logger = logger;
        _tamanhoLote = tamanhoLote;
    }

    public async Task<DeteccaoEstagiosAutomaticosResultado> ExecutarAsync(
        DateTime dataReferencia, CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var varridos = 0;
        var transicoes = 0;
        var retornos = 0;
        var falhas = 0;
        Guid? cursor = null;

        while (true)
        {
            var lote = await _repo.ListarContratosDeteccaoEstagiosAsync(
                referencia, cursor, _tamanhoLote, ct);
            if (lote.Count == 0)
                break;

            foreach (var candidato in lote)
            {
                ct.ThrowIfCancellationRequested();
                varridos++;
                try
                {
                    var registrado = await DetectarAsync(
                        candidato, referencia, ct);
                    if (registrado == Registro.Transicao)
                        transicoes++;
                    else if (registrado == Registro.Retorno)
                        retornos++;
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

        return new DeteccaoEstagiosAutomaticosResultado(
            varridos, transicoes, retornos, falhas);
    }

    private enum Registro
    {
        Nenhum,
        Transicao,
        Retorno,
    }

    /// <summary>
    /// Detecta e registra a transição de um contrato na data
    /// de referência. Estágio duro (3 a 5) não registra nada
    /// — segue a E2, com confirmação do vendedor onde ela
    /// pede. Contrato sem régua gravada ou cancelado também
    /// não registra.
    /// </summary>
    private async Task<Registro> DetectarAsync(
        ContratoDeteccaoEstagiosResult candidato,
        DateTime referencia, CancellationToken ct)
    {
        var dados = await _repo.ObterDadosReguaAsync(
            candidato.IdCliente, candidato.ContratoId, ct);
        if (dados is null || dados.StatusContrato == "cancelado")
            return Registro.Nenhum;

        var calculado = ReguaMontagem.Calcular(dados, referencia);
        return calculado.Estagio switch
        {
            1 or 2 => await RegistrarTransicaoAsync(
                candidato, dados, calculado, referencia, ct),
            0 => await RegistrarRetornoAsync(
                candidato, dados, referencia, ct),
            // 3 a 5: exatamente a E2, sem registro automático
            // e sem efeito novo — a 3.2 não muda a validação.
            _ => Registro.Nenhum,
        };
    }

    private async Task<Registro> RegistrarTransicaoAsync(
        ContratoDeteccaoEstagiosResult candidato,
        DadosReguaContratoResult dados,
        ResultadoRegua calculado,
        DateTime referencia, CancellationToken ct)
    {
        if (calculado.TituloQueMandaId is not { } tituloId
            || calculado.VencimentoTituloQueManda is not { } vencimento)
        {
            return Registro.Nenhum;
        }

        var prazos = ReguaMontagem.Prazos(dados);
        var marcoAviso = calculado.Estagio == 1
            ? "vencido"
            : "tolerancia";
        // F7: o aviso prévio do estágio restritivo deve ser
        // tentado em dia útil antes de ele começar. A conta e
        // o registro ficam aqui; o envio é da tarefa 3.3.
        var dataRestritivo = vencimento.Date.AddDays(
            prazos.DiasCarencia + 1);
        var avisoPrevioEm = EstagioAplicadoRegua.DiaUtilAnteriorA(
            dataRestritivo);

        var dadosDepois = JsonSerializer.Serialize(new
        {
            Origem = "automática",
            Estagio = calculado.Estagio,
            StatusFinanceiro = calculado.StatusFinanceiro,
            TituloId = tituloId,
            VencimentoTitulo = FormatarData(vencimento),
            DiasAtraso = calculado.DiasAtraso,
            DataReferencia = FormatarData(referencia),
            MarcoAviso = marcoAviso,
            ProximoMarcoEm = calculado.ProximoMarcoEm is { } marco
                ? FormatarData(marco)
                : null,
            ProximoEstagio = calculado.ProximoEstagio,
            DataEstagioRestritivo = FormatarData(dataRestritivo),
            AvisoPrevioRestritivoEm = FormatarData(avisoPrevioEm),
            ModoAplicacaoEstagios = dados.ModoAplicacaoEstagios,
        });
        var descricao =
            $"Estágio {calculado.Estagio} ({calculado.StatusFinanceiro}) " +
            "detectado automaticamente pelo job diário, sem " +
            "confirmação do vendedor: título vencido em " +
            $"{FormatarData(vencimento)}, " +
            $"{calculado.DiasAtraso} dia(s) de atraso. " +
            $"Marco de aviso '{marcoAviso}' registrado; " +
            "aviso prévio do estágio restritivo deve ser " +
            $"tentado em {FormatarData(avisoPrevioEm)} " +
            $"(restrito a partir de {FormatarData(dataRestritivo)}).";

        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var gravou = await _repo.RegistrarTransicaoEstagioAsync(
                uow.Connection, uow.Transaction, candidato.ContratoId,
                tituloId, calculado.Estagio, descricao, dadosDepois, ct);
            if (gravou)
                await uow.CommitAsync(ct);
            else
                await uow.RollbackAsync(ct);
            if (!gravou)
                return Registro.Nenhum;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }

        _logTransicao(
            _logger, candidato.ContratoId, calculado.Estagio,
            marcoAviso, null);
        return Registro.Transicao;
    }

    private async Task<Registro> RegistrarRetornoAsync(
        ContratoDeteccaoEstagiosResult candidato,
        DadosReguaContratoResult dados,
        DateTime referencia, CancellationToken ct)
    {
        var ultima = await _repo.ObterUltimaTransicaoEstagioAsync(
            candidato.IdCliente, candidato.ContratoId, ct);
        if (ultima is null || ultima.Estagio == 0)
            return Registro.Nenhum;

        var dadosDepois = JsonSerializer.Serialize(new
        {
            Origem = "automática",
            Estagio = 0,
            StatusFinanceiro = ReguaInadimplencia.StatusDoEstagio(0),
            EstagioAnterior = ultima.Estagio,
            TituloId = ultima.TituloId,
            DataReferencia = FormatarData(referencia),
            MarcoAviso = (string?)null,
            ModoAplicacaoEstagios = dados.ModoAplicacaoEstagios,
        });
        var descricao =
            "Contrato voltou a a_vencer (estágio 0), detectado " +
            "automaticamente pelo job diário: episódio de " +
            $"atraso do estágio {ultima.Estagio} fechado. " +
            "Novo atraso registra transição nova.";

        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var gravou = await _repo.RegistrarTransicaoEstagioAsync(
                uow.Connection, uow.Transaction, candidato.ContratoId,
                ultima.TituloId, 0, descricao, dadosDepois, ct);
            if (gravou)
                await uow.CommitAsync(ct);
            else
                await uow.RollbackAsync(ct);
            if (!gravou)
                return Registro.Nenhum;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }

        _logRetorno(_logger, candidato.ContratoId, null);
        return Registro.Retorno;
    }

    private static string FormatarData(DateTime data) =>
        data.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
