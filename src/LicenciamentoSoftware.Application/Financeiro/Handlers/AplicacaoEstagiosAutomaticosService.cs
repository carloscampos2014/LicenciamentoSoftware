using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo de uma rodada da aplicação automática dos
/// estágios 3 e 4 (tarefa 5.4): contratos varridos,
/// estágios aplicados, já aplicados (no-op idempotente),
/// barrados sem aviso de tolerância tentado, adiados para
/// o próximo dia útil (E7) e falhas isoladas (o lote
/// continua).
/// </summary>
public sealed record AplicacaoEstagiosAutomaticosResultado(
    int ContratosVarridos,
    int Aplicados,
    int JaAplicados,
    int SemAvisoTolerancia,
    int AdiadosDiaUtil,
    int Falhas);

/// <summary>
/// Aplicação automática dos estágios 3 (restrito) e 4
/// (suspenso) da régua de inadimplência (Fase 5, tarefa
/// 5.4, issue #306; decisão H2 fechada em 16/12/2026).
///
/// Correção de Carlos na H2: os estágios 3 e 4 entram
/// automaticamente para TODOS os vendedores, sem flag nem
/// interruptor — o mesmo desenho da F1. A parte da issue
/// #306 que pedia flag própria por vendedor fica
/// substituída: não existe modo "voltar a exigir
/// confirmação" para restrito/suspenso, e o modo
/// manual/automático gravado no contrato (E2) não decide
/// mais nada nesses estágios. A confirmação manual
/// continua valendo só onde ela ainda é a regra: o
/// cancelamento (5), sempre com clique e motivo do
/// vendedor (H5, tarefa 5.5) — nenhum job cancela
/// contrato, e calculado 5 aqui aplica no máximo o 4.
///
/// Proteções contra suspensão indevida, na ordem:
/// - o job roda às 00:55 America/Sao_Paulo, depois da
///   conferência no provedor (00:50) e antes dos avisos
///   (01:00): pagamento que o webhook perdeu já baixou
///   antes de o estágio ser aplicado;
/// - na hora de aplicar, o estágio é recalculado dos
///   títulos abertos com saldo: título baixado ou
///   renegociado entre a detecção e a aplicação derruba
///   o calculado e o estágio não entra;
/// - estágio automático nunca entra antes do aviso de
///   tolerância da tarefa 3.3 tentado para o título que
///   manda (enviado, falhou ou suprimido por opt-out —
///   falha de e-mail não adia o efeito, F7, e opt-out não
///   vira imunidade). Com carência curta, em que o marco
///   "tolerancia" nem existe como aviso próprio, o aviso
///   de "vencido" — que já anuncia a data exata da
///   restrição — é o aviso prévio que conta, na mesma
///   leitura da tarefa 3.3;
/// - com o adiamento de fim de semana/feriado ligado
///   pelo vendedor (E7), o estágio que começaria em dia
///   não útil só é aplicado no próximo dia útil;
/// - cada aplicação grava trilha com o motivo (dias de
///   atraso, título que manda, vencimento e saldo) e
///   origem automática, para o vendedor auditar depois.
///   Rodar o job de novo no mesmo dia não duplica efeito
///   nem trilha (a gravação confere o estágio já gravado
///   sob trava por contrato).
///
/// Pagamento que quita o atraso reverte o estágio pela
/// leitura já existente (estágio calculado na leitura,
/// E1; a baixa encerra a gravação) — a automação não cria
/// um segundo caminho de reversão. Vendedor com o módulo
/// financeiro desligado não entra na varredura, como nos
/// demais jobs da plataforma (F1).
///
/// A varredura é em lotes por cursor de id, sem carregar
/// a carteira inteira (VM com 951 MB). Cada contrato é
/// uma unidade de trabalho própria: a aplicação grava na
/// sua transação e falha isolada não derruba o lote. A
/// data de referência é o "hoje" em America/Sao_Paulo
/// (E7) — quem calcula é o job; aqui ela entra pronta,
/// para o teste ser determinístico.
/// </summary>
public sealed class AplicacaoEstagiosAutomaticosService
{
    private readonly IContratoRepository _repo;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<AplicacaoEstagiosAutomaticosService>
        _logger;
    private readonly int _tamanhoLote;

    private static readonly Action<ILogger, Guid, string, Exception?>
        _logFalhaContrato =
            LoggerMessage.Define<Guid, string>(LogLevel.Error,
                new EventId(1, "AplicacaoEstagios_FalhaContrato"),
                "[AplicacaoEstagios] Falha no contrato {ContratoId}: {Motivo}");

    private static readonly Action<ILogger, Guid, int, int, Exception?>
        _logAplicado =
            LoggerMessage.Define<Guid, int, int>(LogLevel.Information,
                new EventId(2, "AplicacaoEstagios_Aplicado"),
                "[AplicacaoEstagios] Contrato {ContratoId}: estágio {Estagio} aplicado automaticamente, {DiasAtraso} dia(s) de atraso.");

    private static readonly Action<ILogger, Guid, int, Exception?>
        _logSemAviso =
            LoggerMessage.Define<Guid, int>(LogLevel.Information,
                new EventId(3, "AplicacaoEstagios_SemAviso"),
                "[AplicacaoEstagios] Contrato {ContratoId}: estágio {Estagio} calculado, mas o aviso de tolerância ainda não foi tentado para o título que manda — aplicação barrada (H2).");

    public AplicacaoEstagiosAutomaticosService(
        IContratoRepository repo,
        Func<IUnitOfWork> uowFactory,
        ILogger<AplicacaoEstagiosAutomaticosService> logger,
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

    public async Task<AplicacaoEstagiosAutomaticosResultado>
        ExecutarAsync(
            DateTime dataReferencia, CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var varridos = 0;
        var aplicados = 0;
        var jaAplicados = 0;
        var semAviso = 0;
        var adiados = 0;
        var falhas = 0;
        Guid? cursor = null;

        while (true)
        {
            var lote = await _repo
                .ListarContratosAplicacaoEstagiosAsync(
                    referencia, cursor, _tamanhoLote, ct);
            if (lote.Count == 0)
                break;

            foreach (var candidato in lote)
            {
                ct.ThrowIfCancellationRequested();
                varridos++;
                try
                {
                    var desfecho = await AplicarAsync(
                        candidato, referencia, ct);
                    switch (desfecho)
                    {
                        case Desfecho.Aplicado:
                            aplicados++;
                            break;
                        case Desfecho.JaAplicado:
                            jaAplicados++;
                            break;
                        case Desfecho.SemAvisoTolerancia:
                            semAviso++;
                            break;
                        case Desfecho.AdiadoDiaUtil:
                            adiados++;
                            break;
                        default:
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
                    _logFalhaContrato(
                        _logger, candidato.ContratoId, ex.Message, ex);
                }
            }

            cursor = lote[^1].ContratoId;
            if (lote.Count < _tamanhoLote)
                break;
        }

        return new AplicacaoEstagiosAutomaticosResultado(
            varridos, aplicados, jaAplicados, semAviso, adiados,
            falhas);
    }

    private enum Desfecho
    {
        Nenhum,
        Aplicado,
        JaAplicado,
        SemAvisoTolerancia,
        AdiadoDiaUtil,
    }

    /// <summary>
    /// Aplica o estágio 3 ou 4 de um contrato na data de
    /// referência, quando o calculado já cruzou o limiar.
    /// Calculado 0 a 2 não aplica nada (1/2 são a detecção
    /// da tarefa 3.2); calculado 5 aplica no máximo o 4 —
    /// cancelamento nunca é automático (H5).
    /// </summary>
    private async Task<Desfecho> AplicarAsync(
        ContratoAplicacaoEstagiosResult candidato,
        DateTime referencia, CancellationToken ct)
    {
        var dados = await _repo.ObterDadosReguaAsync(
            candidato.IdCliente, candidato.ContratoId, ct);
        if (dados is null
            || dados.StatusContrato is "cancelado" or "encerrado")
        {
            return Desfecho.Nenhum;
        }

        // Conferência na hora da aplicação: o calculado sai
        // dos títulos abertos com saldo agora — pagamento
        // confirmado e baixado (webhook ou conferência das
        // 00:50) derruba o calculado e nada é aplicado.
        var calculado = ReguaMontagem.Calcular(dados, referencia);
        if (calculado.Estagio < 3
            || calculado.TituloQueMandaId is not { } tituloId
            || calculado.VencimentoTituloQueManda is not { } vencimento)
        {
            return Desfecho.Nenhum;
        }

        var alvo = Math.Min(calculado.Estagio, 4);
        if ((dados.EstagioConfirmado ?? 0) >= alvo)
            return Desfecho.JaAplicado;

        var prazos = ReguaMontagem.Prazos(dados);

        // Adiamento E7: efeito que começaria em fim de
        // semana/feriado só vale no próximo dia útil — o
        // job espera esse dia para gravar a aplicação, e a
        // leitura mantém o estágio anterior até lá.
        var seAplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, dados.ModoAplicacaoEstagios,
            alvo, dados.AdiarEfeitoFimSemana, referencia);
        if (seAplicado.EfeitoAdiadoAte is not null)
            return Desfecho.AdiadoDiaUtil;

        var marcosAceitos = MarcosAvisoAceitos(prazos, vencimento);
        var statusAlvo = ReguaInadimplencia.StatusDoEstagio(alvo);
        var motivo =
            $"Aplicação automática do estágio {alvo} " +
            $"({statusAlvo}) pelo job diário das 00:55, sem " +
            "confirmação do vendedor (decisão H2): título " +
            $"vencido em {FormatarData(vencimento)}, " +
            $"{calculado.DiasAtraso} dia(s) de atraso, saldo " +
            $"de {RecalculoVigencia.FormatarReais(calculado.SaldoTituloQueMandaCentavos ?? 0)}.";
        var dadosDepois = JsonSerializer.Serialize(new
        {
            Origem = "automática",
            Estagio = alvo,
            StatusFinanceiro = statusAlvo,
            EstagioCalculado = calculado.Estagio,
            TituloId = tituloId,
            VencimentoTitulo = FormatarData(vencimento),
            DiasAtraso = calculado.DiasAtraso,
            SaldoTituloCentavos =
                calculado.SaldoTituloQueMandaCentavos,
            DataReferencia = FormatarData(referencia),
            MarcosAvisoAceitos = marcosAceitos,
            ModoAplicacaoEstagios = dados.ModoAplicacaoEstagios,
        });

        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        AplicacaoEstagioAutomaticoRegistro registro;
        try
        {
            registro = await _repo
                .RegistrarAplicacaoEstagioAutomaticoAsync(
                    uow.Connection, uow.Transaction,
                    candidato.ContratoId, tituloId, alvo,
                    marcosAceitos, motivo, motivo, dadosDepois, ct);
            if (registro
                == AplicacaoEstagioAutomaticoRegistro.Aplicado)
            {
                await uow.CommitAsync(ct);
            }
            else
            {
                await uow.RollbackAsync(ct);
            }
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }

        switch (registro)
        {
            case AplicacaoEstagioAutomaticoRegistro.Aplicado:
                _logAplicado(
                    _logger, candidato.ContratoId, alvo,
                    calculado.DiasAtraso, null);
                return Desfecho.Aplicado;
            case AplicacaoEstagioAutomaticoRegistro
                    .SemAvisoTolerancia:
                _logSemAviso(
                    _logger, candidato.ContratoId, alvo, null);
                return Desfecho.SemAvisoTolerancia;
            default:
                return Desfecho.JaAplicado;
        }
    }

    /// <summary>
    /// Marcos de aviso que contam como "aviso de
    /// tolerância tentado" para o título que manda (H2):
    /// o marco "tolerancia" da tarefa 3.3 — tentado no
    /// último dia útil antes do restrito — e, quando a
    /// carência é curta demais para esse marco existir
    /// como aviso próprio, o marco "vencido", que já
    /// anuncia a data exata da restrição (mesma leitura do
    /// MarcoVigente da tarefa 3.3). Qualquer resultado
    /// registrado conta: enviado, falhou ou suprimido.
    /// </summary>
    internal static IReadOnlyList<string> MarcosAvisoAceitos(
        PrazosRegua prazos, DateTime vencimento)
    {
        var restritoEm = vencimento.Date.AddDays(
            prazos.DiasCarencia + 1);
        var toleranciaEm =
            EstagioAplicadoRegua.DiaUtilAnteriorA(restritoEm);
        var toleranciaExiste = prazos.DiasCarencia >= 2
            && toleranciaEm > vencimento.Date.AddDays(1);
        return toleranciaExiste
            ? ["tolerancia"]
            : ["tolerancia", "vencido"];
    }

    private static string FormatarData(DateTime data) =>
        data.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
