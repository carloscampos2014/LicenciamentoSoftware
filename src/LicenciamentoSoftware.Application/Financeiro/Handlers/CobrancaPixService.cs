using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Resumo de uma rodada do job de cobranças Pix
/// (tarefa 4.3): candidatas varridas, cobranças
/// concluídas com QR, encerradas por vencimento/
/// fechamento do título e falhas isoladas — a falha
/// de um vendedor/provedor não derruba o lote (G2).
/// </summary>
public sealed record CobrancaPixRodadaResultado(
    int Candidatas,
    int Concluidas,
    int Encerradas,
    int Falhas);

/// <summary>
/// Cobrança Pix ao gerar a fatura (Fase 4, tarefa
/// 4.3, issue #298; decisões G1/G2/G7 fechadas em
/// 15/12/2026).
///
/// A cobrança nasce junto com a fatura como passo
/// separado e repetível (G2): a linha pendente grava
/// antes da chamada ao provedor, a chamada acontece
/// fora de transação com a credencial do ambiente
/// ativo do vendedor (G7) e a conclusão grava id do
/// provedor, copia-e-cola e trilha. Falha do provedor
/// nunca bloqueia título, fatura, aviso ou PDF: fica
/// registrada na linha e na trilha, visível na tela
/// da fatura, e a nova tentativa acontece no job
/// diário, no download/reenvio do PDF e na emissão
/// sob demanda — enquanto o título não venceu.
/// Sem credencial ativa, nada é tentado e nenhuma
/// linha nasce: fatura sem Pix, baixa manual.
///
/// Valor: o total devido aberto na criação (saldo de
/// principal + multa/juros abertos da composição
/// E3) — no nascimento normal da fatura é o valor
/// dela (ex.: R$ 270,00); baixa parcial anterior à
/// criação reduz o QR em vez de cobrar a mais. A
/// composição fica fotografada na linha. Validade
/// só até o fim do dia do vencimento em
/// America/Sao_Paulo (G1): vencido, expira sem
/// reemissão e o acerto é manual; título pago,
/// cancelado ou renegociado cancela a cobrança (com
/// cancelamento no provedor quando há id) e o PDF
/// novo nunca mostra QR pagável. Substituta de
/// renegociação com vencimento futuro é título novo:
/// nasce com Pix novo, válido até o vencimento dela.
///
/// Referência própria determinística por título
/// ("LM" + id do título), usada como
/// external_reference, txid e chave de idempotência:
/// repetir a criação — clique duplo, job de novo,
/// corrida — não duplica cobrança nem no banco
/// (uma por título) nem no provedor. E-mail do
/// pagador é o de cobrança do cliente final, senão o
/// cadastrado (ambiguidade A2: o mínimo exigido,
/// nada além). Nenhuma credencial entra em linha,
/// trilha, log ou PDF.
/// </summary>
public sealed class CobrancaPixService
{
    private static readonly TimeZoneInfo FusoSaoPaulo =
        TimeZoneInfo.FindSystemTimeZoneById(
            "America/Sao_Paulo");

    private readonly IContratoRepository _contratos;
    private readonly ICredencialProvedorRepository _credenciais;
    private readonly ICobrancaPixRepository _cobrancas;
    private readonly IProtetorCredencialProvedor _protetor;
    private readonly IProvedorPix _provedor;
    private readonly Func<IUnitOfWork> _uowFactory;
    private readonly ILogger<CobrancaPixService> _logger;
    private readonly int _tamanhoLote;

    private static readonly Action<ILogger, Guid, string, Exception?>
        _logFalhaCandidata =
            LoggerMessage.Define<Guid, string>(
                LogLevel.Error,
                new EventId(1, "CobrancaPix_FalhaCandidata"),
                "[CobrancaPix] Falha na fatura {FaturaId}: {Motivo}");

    public CobrancaPixService(
        IContratoRepository contratos,
        ICredencialProvedorRepository credenciais,
        ICobrancaPixRepository cobrancas,
        IProtetorCredencialProvedor protetor,
        IProvedorPix provedor,
        Func<IUnitOfWork> uowFactory,
        ILogger<CobrancaPixService> logger,
        int tamanhoLote = 100)
    {
        if (tamanhoLote < 1)
            throw new ArgumentOutOfRangeException(
                nameof(tamanhoLote),
                "Lote deve ter ao menos 1 fatura.");
        _contratos = contratos;
        _credenciais = credenciais;
        _cobrancas = cobrancas;
        _protetor = protetor;
        _provedor = provedor;
        _uowFactory = uowFactory;
        _logger = logger;
        _tamanhoLote = tamanhoLote;
    }

    /// <summary>
    /// Referência própria da cobrança do título:
    /// determinística, até 64 caracteres, é o
    /// external_reference/txid e a chave de
    /// idempotência no provedor.
    /// </summary>
    public static string ReferenciaDe(Guid tituloId) =>
        "LM" + tituloId.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>
    /// Fim do dia do vencimento em America/Sao_Paulo
    /// (G1/E7): o instante em que o Pix expira.
    /// </summary>
    public static DateTimeOffset ValidadeAte(
        DateTime vencimento)
    {
        var fimLocal = vencimento.Date
            .AddDays(1).AddTicks(-1);
        return new DateTimeOffset(
            fimLocal, FusoSaoPaulo.GetUtcOffset(fimLocal));
    }

    /// <summary>
    /// Rodada do job diário (G2): cria a cobrança que
    /// falta e sincroniza a pendente cujo título
    /// venceu ou fechou, em lotes por cursor. Falha
    /// isolada fica no resumo e no log; o lote
    /// continua e amanhã tenta de novo.
    /// </summary>
    public async Task<CobrancaPixRodadaResultado>
        ExecutarAsync(
            DateTime dataReferencia,
            CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var candidatas = 0;
        var concluidas = 0;
        var encerradas = 0;
        var falhas = 0;
        Guid? cursor = null;

        while (true)
        {
            var lote = await _cobrancas.ListarCandidatasAsync(
                referencia, cursor, _tamanhoLote, ct);
            if (lote.Count == 0)
                break;

            foreach (var candidata in lote)
            {
                ct.ThrowIfCancellationRequested();
                candidatas++;
                try
                {
                    var fatura = await _contratos
                        .BuscarFaturaAsync(
                            candidata.IdCliente,
                            candidata.FaturaId, ct);
                    if (fatura is null)
                        continue;
                    var linha = await GarantirAsync(
                        candidata.IdCliente, fatura,
                        referencia, atorUsuarioId: null,
                        origemAutomatica: true, ct);
                    if (linha is null)
                        continue;
                    if (linha.Estado == "pendente"
                        && !string.IsNullOrWhiteSpace(
                            linha.CopiaECola))
                        concluidas++;
                    else if (linha.Estado is "cancelada"
                             or "expirada")
                        encerradas++;
                    else
                        falhas++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    falhas++;
                    _logFalhaCandidata(
                        _logger, candidata.FaturaId,
                        ex.Message, ex);
                }
            }

            cursor = lote[^1].FaturaId;
            if (lote.Count < _tamanhoLote)
                break;
        }

        return new CobrancaPixRodadaResultado(
            candidatas, concluidas, encerradas, falhas);
    }

    /// <summary>
    /// Garante a cobrança da fatura na data de
    /// referência, repetível sem duplicar: concluída
    /// devolve como está; pendente sem QR tenta de
    /// novo; título vencido/fechado sincroniza para
    /// expirada/cancelada; sem credencial ativa ou
    /// módulo desligado, nada é tentado. Nunca lança
    /// por falha do provedor (G2) — a falha volta na
    /// linha, registrada.
    /// </summary>
    public async Task<LinhaCobrancaPix?> GarantirAsync(
        Guid idCliente, FaturaResult fatura,
        DateTime dataReferencia, Guid? atorUsuarioId,
        bool origemAutomatica,
        CancellationToken ct = default)
    {
        var referencia = dataReferencia.Date;
        var existente = await _cobrancas
            .BuscarPorFaturaAsync(idCliente, fatura.Id, ct);

        if (!await _contratos.ModuloFinanceiroAtivoAsync(
                idCliente, ct))
            return existente;

        // Título fechado, fatura paga/cancelada/
        // renegociada (contrato cancelado fecha a
        // fatura sem fechar o título) ou vencido: nada
        // de criar nem reemitir (G1) — sincroniza a
        // pendente para cancelada/expirada e devolve o
        // estado final.
        if (TituloFechado(fatura)
            || fatura.Status is "paga" or "cancelada"
                or "renegociada"
            || referencia > fatura.Vencimento.Date)
        {
            if (existente is { Estado: "pendente" })
            {
                await SincronizarAsync(
                    idCliente, existente, fatura,
                    referencia, atorUsuarioId,
                    origemAutomatica, ct);
                existente = await _cobrancas
                    .BuscarPorFaturaAsync(
                        idCliente, fatura.Id, ct);
            }
            return existente;
        }

        if (existente is not null
            && (existente.Estado != "pendente"
                || !string.IsNullOrWhiteSpace(
                    existente.CopiaECola)))
            return existente;

        // Credencial do ambiente ativo (G7): sem ela,
        // fatura sem Pix e nenhuma linha nasce (G2).
        var status = await _credenciais.ObterStatusAsync(
            idCliente, ct);
        if (!AmbienteProvedorTexto.TentarParse(
                status.AmbienteAtivo, out var ambiente))
            return existente;
        var linhaCredencial = await _credenciais.BuscarAsync(
            idCliente, ambiente, ct);
        if (linhaCredencial is null)
            return existente;

        // Composição aberta na data da criação (E3):
        // saldo de principal + multa/juros abertos.
        var dadosEncargos = await _contratos
            .ObterDadosEncargosTituloAsync(
                idCliente, fatura.TituloId, ct);
        if (dadosEncargos is null)
            return existente;
        var composicao = EncargosAtraso.Calcular(
            dadosEncargos.ValorCentavos,
            dadosEncargos.Vencimento,
            referencia,
            new ConfiguracaoEncargos(
                dadosEncargos.MultaPercentual,
                dadosEncargos.JurosMensalPercentual),
            dadosEncargos.Lancamentos);
        if (composicao.TotalDevidoCentavos <= 0)
            return existente;

        var envio = await _contratos.ObterDadosAvisoAsync(
            idCliente, fatura.ContratoId, ct);
        var emailPagador = (string.IsNullOrWhiteSpace(
                envio?.EmailCobranca)
            ? envio?.ClienteFinalEmail
                ?? fatura.ClienteFinalEmail
            : envio.EmailCobranca)?.Trim();

        var validade = ValidadeAte(fatura.Vencimento);
        var referenciaCobranca = ReferenciaDe(fatura.TituloId);
        var agora = DateTime.UtcNow;
        var pendente = new LinhaCobrancaPix(
            existente?.Id ?? Guid.NewGuid(),
            idCliente,
            fatura.ContratoId,
            fatura.TituloId,
            fatura.Id,
            AmbienteProvedorTexto.ParaTexto(ambiente),
            referenciaCobranca,
            referenciaCobranca,
            null,
            composicao.TotalDevidoCentavos,
            composicao.SaldoPrincipalCentavos,
            composicao.MultaCentavos,
            composicao.JurosCentavos,
            null,
            validade.UtcDateTime,
            "pendente",
            null,
            existente?.Tentativas ?? 0,
            existente?.UltimoErroTipo,
            existente?.UltimoErroMensagem,
            existente?.CriadoEm ?? agora,
            agora);

        // Linha pendente primeiro, fora da chamada:
        // se o provedor cair, a falha tem onde morar
        // e a nova tentativa retoma a mesma linha.
        using (var uow = _uowFactory())
        {
            await uow.BeginAsync(cancellationToken: ct);
            try
            {
                pendente = await _cobrancas
                    .InserirPendenteAsync(
                        uow.Connection, uow.Transaction,
                        pendente, ct);
                if (pendente.Estado == "pendente"
                    && string.IsNullOrWhiteSpace(
                        pendente.CopiaECola)
                    && (pendente.ValorCentavos
                            != composicao.TotalDevidoCentavos
                        || pendente.Ambiente
                            != AmbienteProvedorTexto
                                .ParaTexto(ambiente)))
                {
                    await _cobrancas.AtualizarPendenteAsync(
                        uow.Connection, uow.Transaction,
                        pendente with
                        {
                            Ambiente = AmbienteProvedorTexto
                                .ParaTexto(ambiente),
                            ValorCentavos =
                                composicao.TotalDevidoCentavos,
                            ValorPrincipalCentavos =
                                composicao
                                    .SaldoPrincipalCentavos,
                            ValorMultaCentavos =
                                composicao.MultaCentavos,
                            ValorJurosCentavos =
                                composicao.JurosCentavos,
                            ValidadeAte = validade.UtcDateTime,
                        }, ct);
                    pendente = pendente with
                    {
                        Ambiente = AmbienteProvedorTexto
                            .ParaTexto(ambiente),
                        ValorCentavos =
                            composicao.TotalDevidoCentavos,
                        ValorPrincipalCentavos =
                            composicao.SaldoPrincipalCentavos,
                        ValorMultaCentavos =
                            composicao.MultaCentavos,
                        ValorJurosCentavos =
                            composicao.JurosCentavos,
                        ValidadeAte = validade.UtcDateTime,
                    };
                }
                await uow.CommitAsync(ct);
            }
            catch
            {
                await uow.RollbackAsync(ct);
                throw;
            }
        }

        if (pendente.Estado != "pendente"
            || !string.IsNullOrWhiteSpace(
                pendente.CopiaECola))
            return pendente;

        if (string.IsNullOrWhiteSpace(emailPagador))
        {
            await RegistrarFalhaAsync(
                pendente, fatura,
                TipoErroProvedor.RequisicaoInvalida,
                "Cliente final sem e-mail de cobrança " +
                "cadastrado: o provedor exige o e-mail " +
                "do pagador para criar a cobrança Pix.",
                atorUsuarioId, origemAutomatica, ct);
            return await _cobrancas.BuscarPorFaturaAsync(
                idCliente, fatura.Id, ct);
        }

        CredencialProvedor credencial;
        try
        {
            credencial = new CredencialProvedor(
                ambiente,
                _protetor.Desproteger(
                    linhaCredencial.AccessTokenProtegido),
                _protetor.Desproteger(
                    linhaCredencial.SegredoWebhookProtegido));
        }
        catch (CryptographicException)
        {
            await RegistrarFalhaAsync(
                pendente, fatura,
                TipoErroProvedor.CredencialInvalida,
                "A credencial guardada não pôde ser " +
                "lida (chave de proteção). Recadastre a " +
                "credencial na tela Provedor Pix.",
                atorUsuarioId, origemAutomatica, ct);
            return await _cobrancas.BuscarPorFaturaAsync(
                idCliente, fatura.Id, ct);
        }

        ResultadoProvedor<CobrancaProvedor> resultado;
        try
        {
            resultado = await _provedor.CriarCobrancaAsync(
                credencial,
                new NovaCobrancaPix(
                    referenciaCobranca,
                    pendente.ValorCentavos,
                    emailPagador,
                    validade,
                    $"Fatura {fatura.Numero} - titulo " +
                    fatura.TituloNumero.ToString(
                        CultureInfo.InvariantCulture),
                    referenciaCobranca),
                ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            resultado = ResultadoProvedor
                .Falha<CobrancaProvedor>(new ErroProvedor(
                    TipoErroProvedor.ProvedorIndisponivel,
                    "Falha inesperada ao falar com o " +
                    $"provedor ({ex.GetType().Name}).",
                    null, null));
        }

        if (!resultado.Sucesso
            || resultado.Valor is null
            || string.IsNullOrWhiteSpace(
                resultado.Valor.CopiaECola))
        {
            var erro = resultado.Erro ?? new ErroProvedor(
                TipoErroProvedor.RespostaInvalida,
                "O provedor respondeu sem o copia e " +
                "cola do Pix.",
                null, null);
            await RegistrarFalhaAsync(
                pendente, fatura, erro.Tipo, erro.Mensagem,
                atorUsuarioId, origemAutomatica, ct);
            return await _cobrancas.BuscarPorFaturaAsync(
                idCliente, fatura.Id, ct);
        }

        var criada = resultado.Valor!;
        using (var uow = _uowFactory())
        {
            await uow.BeginAsync(cancellationToken: ct);
            try
            {
                var concluiu = await _cobrancas
                    .ConcluirCriacaoAsync(
                        uow.Connection, uow.Transaction,
                        pendente.Id, criada.IdProvedor,
                        criada.CopiaECola,
                        criada.StatusProvedor,
                        criada.DetalheStatusProvedor, ct);
                if (concluiu)
                {
                    await InserirTrilhaAsync(
                        uow, fatura, pendente,
                        "cobranca_pix_criada",
                        $"Cobrança Pix de " +
                        $"{AvisosCobrancaService.FormatarReais(pendente.ValorCentavos)} " +
                        $"criada na conta do vendedor " +
                        $"(ambiente {pendente.Ambiente}) " +
                        $"para a fatura {fatura.Numero}, " +
                        $"válida até o fim de " +
                        $"{fatura.Vencimento.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)} " +
                        "(vencimento, G1). O dinheiro cai " +
                        "direto na conta do vendedor.",
                        atorUsuarioId, origemAutomatica,
                        erroTipo: null, ct);
                }
                await uow.CommitAsync(ct);
            }
            catch
            {
                await uow.RollbackAsync(ct);
                throw;
            }
        }

        return await _cobrancas.BuscarPorFaturaAsync(
            idCliente, fatura.Id, ct);
    }

    /// <summary>
    /// Estado do Pix para o PDF da fatura no momento
    /// da geração: garante/sincroniza a cobrança
    /// (nova tentativa incluída, G2) e traduz para o
    /// desenho — pagável só a vencer com copia-e-cola;
    /// vencida com o total atualizado exato da
    /// composição E3; paga/cancelada/renegociada sem
    /// QR; sem credencial ou com falha, indisponível.
    /// </summary>
    public async Task<FaturaPdfPix> PrepararPdfAsync(
        Guid idCliente, FaturaResult fatura,
        DateTime geradoEm, Guid? atorUsuarioId,
        bool origemAutomatica,
        CancellationToken ct = default)
    {
        var linha = await GarantirAsync(
            idCliente, fatura, geradoEm.Date,
            atorUsuarioId, origemAutomatica, ct);

        if (TituloFechado(fatura)
            || fatura.Status is "paga" or "cancelada"
                or "renegociada")
            return new FaturaPdfPix("cancelada");

        if (geradoEm.Date > fatura.Vencimento.Date
            || linha?.Estado == "expirada")
        {
            long? total = null;
            var dadosEncargos = await _contratos
                .ObterDadosEncargosTituloAsync(
                    idCliente, fatura.TituloId, ct);
            if (dadosEncargos is not null)
            {
                total = EncargosAtraso.Calcular(
                    dadosEncargos.ValorCentavos,
                    dadosEncargos.Vencimento,
                    geradoEm.Date,
                    new ConfiguracaoEncargos(
                        dadosEncargos.MultaPercentual,
                        dadosEncargos.JurosMensalPercentual),
                    dadosEncargos.Lancamentos)
                    .TotalDevidoCentavos;
            }
            return new FaturaPdfPix(
                "expirada",
                TotalAtualizadoCentavos: total,
                Ambiente: linha?.Ambiente);
        }

        if (linha is { Estado: "pendente" }
            && !string.IsNullOrWhiteSpace(linha.CopiaECola))
        {
            return new FaturaPdfPix(
                "pagavel",
                linha.CopiaECola,
                linha.ValorCentavos,
                linha.ValidadeAte,
                Ambiente: linha.Ambiente);
        }

        return new FaturaPdfPix(
            linha?.Estado == "cancelada"
                ? "cancelada"
                : "indisponivel",
            Ambiente: linha?.Ambiente);
    }

    /// <summary>
    /// Sincroniza a cobrança do título depois de uma
    /// transição dele (baixa que quitou, renegociação):
    /// pendente vira cancelada, com cancelamento no
    /// provedor quando há id e credencial do ambiente
    /// da cobrança. Falha do provedor não reabre o QR
    /// no PDF — fica registrada e o estado local
    /// encerra igual (pagamento que entrar depois é
    /// divergência da fila, tarefa 4.7).
    /// </summary>
    public async Task SincronizarTituloAsync(
        Guid idCliente, Guid tituloId,
        DateTime dataReferencia, Guid? atorUsuarioId,
        bool origemAutomatica,
        CancellationToken ct = default)
    {
        var linha = await _cobrancas.BuscarPorTituloAsync(
            idCliente, tituloId, ct);
        if (linha is not { Estado: "pendente" })
            return;
        var fatura = await _contratos.BuscarFaturaAsync(
            idCliente, linha.FaturaId, ct);
        if (fatura is null)
            return;
        await SincronizarAsync(
            idCliente, linha, fatura, dataReferencia.Date,
            atorUsuarioId, origemAutomatica, ct);
    }

    private async Task SincronizarAsync(
        Guid idCliente, LinhaCobrancaPix linha,
        FaturaResult fatura, DateTime referencia,
        Guid? atorUsuarioId, bool origemAutomatica,
        CancellationToken ct)
    {
        string estadoFinal;
        string motivo;
        if (TituloFechado(fatura)
            || fatura.Status is "paga" or "cancelada"
                or "renegociada")
        {
            estadoFinal = "cancelada";
            motivo = fatura.Status switch
            {
                "paga" => "título pago",
                "renegociada" => "título renegociado",
                _ => "título cancelado",
            };
        }
        else if (referencia > fatura.Vencimento.Date)
        {
            estadoFinal = "expirada";
            motivo = "vencimento atingido sem pagamento " +
                     "(G1: sem reemissão, acerto manual)";
        }
        else
        {
            return;
        }

        // Cancelamento no provedor só no fechamento do
        // título: expirada já morreu pela validade.
        string? statusProvedor = linha.StatusProvedor;
        string? falhaCancelamento = null;
        if (estadoFinal == "cancelada"
            && !string.IsNullOrWhiteSpace(linha.IdProvedor)
            && AmbienteProvedorTexto.TentarParse(
                linha.Ambiente, out var ambiente))
        {
            var linhaCredencial = await _credenciais
                .BuscarAsync(idCliente, ambiente, ct);
            if (linhaCredencial is not null)
            {
                try
                {
                    var credencial = new CredencialProvedor(
                        ambiente,
                        _protetor.Desproteger(
                            linhaCredencial
                                .AccessTokenProtegido),
                        _protetor.Desproteger(
                            linhaCredencial
                                .SegredoWebhookProtegido));
                    var resultado = await _provedor
                        .CancelarCobrancaAsync(
                            credencial, linha.IdProvedor, ct);
                    if (resultado.Sucesso
                        && resultado.Valor is not null)
                    {
                        statusProvedor =
                            resultado.Valor.StatusProvedor
                            ?? statusProvedor;
                    }
                    else
                    {
                        falhaCancelamento =
                            resultado.Erro?.Mensagem
                            ?? "provedor não confirmou o " +
                               "cancelamento";
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    falhaCancelamento =
                        $"falha inesperada ({ex.GetType().Name})";
                }
            }
        }

        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            var encerrou = await _cobrancas.EncerrarAsync(
                uow.Connection, uow.Transaction,
                linha.Id, estadoFinal, statusProvedor, ct);
            if (encerrou)
            {
                if (falhaCancelamento is not null)
                {
                    await _cobrancas.RegistrarFalhaAsync(
                        uow.Connection, uow.Transaction,
                        linha.Id,
                        TipoErroProvedor
                            .ProvedorIndisponivel.ToString(),
                        "Cancelamento no provedor falhou: " +
                        falhaCancelamento,
                        ct);
                }
                await InserirTrilhaAsync(
                    uow, fatura, linha,
                    estadoFinal == "cancelada"
                        ? "cobranca_pix_cancelada"
                        : "cobranca_pix_expirada",
                    $"Cobrança Pix da fatura {fatura.Numero} " +
                    $"{estadoFinal}: {motivo}. PDF novo não " +
                    "mostra QR pagável." +
                    (falhaCancelamento is null
                        ? string.Empty
                        : " O cancelamento no provedor " +
                          "falhou e ficou registrado; " +
                          "pagamento que entrar vai para " +
                          "a conciliação."),
                    atorUsuarioId, origemAutomatica,
                    erroTipo: null, ct);
            }
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    private async Task RegistrarFalhaAsync(
        LinhaCobrancaPix linha, FaturaResult fatura,
        TipoErroProvedor erroTipo, string erroMensagem,
        Guid? atorUsuarioId, bool origemAutomatica,
        CancellationToken ct)
    {
        var mensagem = erroMensagem.Length > 500
            ? erroMensagem[..500]
            : erroMensagem;
        using var uow = _uowFactory();
        await uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _cobrancas.RegistrarFalhaAsync(
                uow.Connection, uow.Transaction,
                linha.Id, erroTipo.ToString(), mensagem, ct);
            await InserirTrilhaAsync(
                uow, fatura, linha,
                "cobranca_pix_falha",
                $"Criação da cobrança Pix da fatura " +
                $"{fatura.Numero} falhou ({erroTipo}): " +
                $"{mensagem} Fatura e aviso saem sem Pix " +
                "e a tentativa se repete enquanto o " +
                "título não venceu (G2).",
                atorUsuarioId, origemAutomatica,
                erroTipo.ToString(), ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    private async Task InserirTrilhaAsync(
        IUnitOfWork uow, FaturaResult fatura,
        LinhaCobrancaPix linha, string tipoEvento,
        string descricao, Guid? atorUsuarioId,
        bool origemAutomatica, string? erroTipo,
        CancellationToken ct)
    {
        await _contratos.InserirEventoTrilhaTituloAsync(
            uow.Connection, uow.Transaction,
            fatura.ContratoId, fatura.TituloId,
            tipoEvento, descricao, atorUsuarioId,
            JsonSerializer.Serialize(new
            {
                Origem = origemAutomatica
                    ? "automática"
                    : "manual",
                FaturaId = fatura.Id,
                Numero = fatura.Numero,
                CobrancaPixId = linha.Id,
                linha.Referencia,
                linha.Ambiente,
                linha.ValorCentavos,
                linha.ValorPrincipalCentavos,
                linha.ValorMultaCentavos,
                linha.ValorJurosCentavos,
                ValidadeAte = linha.ValidadeAte.ToString(
                    "yyyy-MM-ddTHH:mm:ssZ",
                    CultureInfo.InvariantCulture),
                ErroTipo = erroTipo,
            }),
            origemAutomatica ? "sistema" : "vendedor",
            ct);
    }

    private static bool TituloFechado(FaturaResult fatura) =>
        fatura.TituloStatus is "baixado" or "cancelado"
            or "renegociado";
}
