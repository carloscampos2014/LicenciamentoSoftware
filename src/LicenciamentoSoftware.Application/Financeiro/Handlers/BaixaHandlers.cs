using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Application.Financeiro.Validators;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Recálculo da vigência derivada (spec 4.3), compartilhado por
/// baixa, estorno e cadastro do contrato: lê os títulos quitados
/// na transação, deriva o fim da vigência (início + teste +
/// períodos quitados, política do contrato) e move a vigência
/// técnica da licença. Compra única totalmente quitada encerra o
/// contrato; estorno que reabre parcela volta o contrato a ativo.
/// Todo efeito grava trilha na mesma transação.
/// </summary>
public static class RecalculoVigencia
{
    public static Task<DateTime> RecalcularAsync(
        IContratoRepository repo, IUnitOfWork uow,
        ContratoDetalheResult contrato, Guid? atorUsuarioId,
        CancellationToken ct)
        => RecalcularAsync(
            repo, uow, contrato.Id, contrato.LicencaId, contrato.Tipo,
            contrato.DataInicio ?? DateTime.MinValue,
            contrato.PeriodoTesteDias, contrato.PoliticaPosQuitacao,
            contrato.Status, contrato.LicencaVigenciaFim,
            atorUsuarioId, ct);

    public static async Task<DateTime> RecalcularAsync(
        IContratoRepository repo, IUnitOfWork uow,
        Guid contratoId, Guid licencaId, string tipoContrato,
        DateTime dataInicio, int periodoTesteDias,
        string? politicaPosQuitacao, string statusContrato,
        DateTime? vigenciaFimAntes, Guid? atorUsuarioId,
        CancellationToken ct)
    {
        var quitados = tipoContrato == "compra_unica"
            ? []
            : await repo.ListarTitulosQuitadosAsync(
                uow.Connection, uow.Transaction, contratoId, ct);
        var compraUnicaQuitada = tipoContrato == "compra_unica"
            && await repo.CompraUnicaQuitadaAsync(
                uow.Connection, uow.Transaction, contratoId, ct);

        var fim = VigenciaFinanceira.CalcularFim(
            tipoContrato, dataInicio, periodoTesteDias,
            politicaPosQuitacao, quitados, compraUnicaQuitada);

        await repo.AtualizarVigenciaLicencaAsync(
            uow.Connection, uow.Transaction, licencaId,
            dataInicio, fim, ct);

        if (vigenciaFimAntes?.Date != fim.Date)
        {
            var dadosDepois = JsonSerializer.Serialize(new
            {
                VigenciaFimAntes = vigenciaFimAntes?.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                VigenciaFim = fim.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                TitulosQuitados = quitados.Count,
                CompraUnicaQuitada = compraUnicaQuitada,
            });
            await repo.InserirEventoTrilhaAsync(
                uow.Connection, uow.Transaction, contratoId,
                "vigencia",
                compraUnicaQuitada
                    ? "Compra única quitada: licença definitiva."
                    : $"Vigência recalculada dos títulos quitados: " +
                      $"válida até {fim:dd/MM/yyyy}.",
                atorUsuarioId, dadosDepois, ct);
        }

        if (compraUnicaQuitada && statusContrato == "ativo")
        {
            await repo.AtualizarStatusContratoAsync(
                uow.Connection, uow.Transaction, contratoId,
                "encerrado", ct);
            await repo.InserirEventoTrilhaAsync(
                uow.Connection, uow.Transaction, contratoId,
                "encerramento",
                "Contrato encerrado: compra única quitada por completo.",
                atorUsuarioId, null, ct);
        }
        else if (!compraUnicaQuitada
                 && tipoContrato == "compra_unica"
                 && statusContrato == "encerrado")
        {
            await repo.AtualizarStatusContratoAsync(
                uow.Connection, uow.Transaction, contratoId,
                "ativo", ct);
            await repo.InserirEventoTrilhaAsync(
                uow.Connection, uow.Transaction, contratoId,
                "edicao",
                "Contrato reaberto: estorno desfez a quitação da compra única.",
                atorUsuarioId, null, ct);
        }

        return fim;
    }

    /// <summary>
    /// Baixa que tira o atraso encerra o estágio aplicado
    /// confirmado na mesma transação (decisões E1/E2,
    /// tarefa 2.6): recalcula a régua já com o lançamento
    /// gravado e, se o calculado caiu abaixo do
    /// confirmado, encerra a confirmação com trilha.
    /// Parcial que mantém o estágio não encerra nada.
    /// Compartilhado pela baixa manual e pela automática
    /// do Pix (tarefa 4.5) — um caminho só.
    /// </summary>
    internal static async Task
        EncerrarConfirmacaoSeBaixaReverteuAsync(
            IContratoRepository repo, IUnitOfWork uow,
            Guid idCliente, Guid contratoId, Guid baixaId,
            Guid? atorUsuarioId, string ator,
            CancellationToken ct)
    {
        var dadosRegua = await repo
            .ObterDadosReguaTransacaoAsync(
                uow.Connection, uow.Transaction,
                idCliente, contratoId, ct);
        if (dadosRegua?.EstagioConfirmado is not { } confirmado)
            return;
        var referencia = ReguaInadimplencia.DataReferencia(
            DateTimeOffset.UtcNow);
        var calculado = ReguaInadimplencia.Calcular(
            dadosRegua.StatusContrato,
            dadosRegua.TitulosAbertos,
            new PrazosRegua(
                dadosRegua.DiasCarencia,
                dadosRegua.DiasAteRestrito,
                dadosRegua.DiasAteSuspensao,
                dadosRegua.PrazoXDias,
                dadosRegua.DiasAteCancelamento),
            referencia);
        if (calculado.Estagio >= confirmado)
            return;
        await repo.EncerrarConfirmacaoAtivaAsync(
            uow.Connection, uow.Transaction, contratoId,
            "baixa_reverteu_estagio", ct);
        await repo.InserirEventoTrilhaAsync(
            uow.Connection, uow.Transaction, contratoId,
            "estagio_revertido_baixa",
            $"Baixa reverteu o estágio aplicado {confirmado}: " +
            $"estágio calculado agora é {calculado.Estagio} " +
            $"({calculado.StatusFinanceiro}).",
            atorUsuarioId,
            JsonSerializer.Serialize(new
            {
                EstagioConfirmadoEncerrado = confirmado,
                EstagioCalculado = calculado.Estagio,
                BaixaId = baixaId,
            }),
            ator, ct);
    }

    internal static string FormatarReais(long centavos)
    {
        var sinal = centavos < 0 ? "-" : string.Empty;
        var abs = Math.Abs(centavos);
        var reais = (abs / 100).ToString(
                "N0", CultureInfo.InvariantCulture)
            .Replace(",", ".");
        return $"{sinal}R$ {reais},{abs % 100:00}";
    }

    internal static string FormaTexto(string? forma) => forma switch
    {
        "pix_manual" => "Pix manual",
        "pix_automatico" => "Pix automático",
        "transferencia" => "transferência",
        "boleto" => "boleto",
        "cartao" => "cartão",
        "dinheiro" => "dinheiro",
        "outro" => "outro",
        _ => forma ?? string.Empty,
    };
}

/// <summary>
/// Baixa manual (tarefa 1.4, decisão D5; encargos na tarefa
/// 2.2, decisão E3): o valor recebido abate juros, depois multa,
/// depois principal, sobre a composição aberta recalculada na
/// data da baixa — parcial só abate o devido; quitação é pagar
/// o total devido (principal + encargos) e estende a vigência
/// em exatamente um período conforme a política do contrato
/// (sugestão 0.2-A: do fim da vigência atual — adiantado
/// acumula, nunca encurta). Valor acima do total devido é
/// rejeitado limpo, sem 500: excedente é conciliação da Fase 4.
/// Quitar título vencido além da suspensão reverte a suspensão
/// na consulta seguinte (T1.4.6), porque a validação lê o saldo
/// de principal aberto do título.
/// </summary>
public sealed class RegistrarBaixaHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly CobrancaPixService? _cobrancasPix;
    private readonly RegistrarBaixaValidator _validator = new();

    public RegistrarBaixaHandler(
        IContratoRepository repo, IUnitOfWork uow,
        CobrancaPixService? cobrancasPix = null)
    {
        _repo = repo;
        _uow = uow;
        _cobrancasPix = cobrancasPix;
    }

    public async Task<RegistrarBaixaResult> HandleAsync(
        RegistrarBaixaCommand command, CancellationToken ct = default)
    {
        var validacao = await _validator.ValidateAsync(command, ct);
        if (!validacao.IsValid)
            return new RegistrarBaixaResult.Invalido(
                validacao.Errors.Select(e => e.ErrorMessage).ToList());

        if (!await _repo.ModuloFinanceiroAtivoAsync(command.IdCliente, ct))
            return new RegistrarBaixaResult.ModuloInativo();

        var titulo = await _repo.BuscarTituloDoVendedorAsync(
            command.IdCliente, command.TituloId, ct);
        if (titulo is null)
            return new RegistrarBaixaResult.NaoEncontrado();
        if (titulo.Status == "cancelado")
            return new RegistrarBaixaResult.Invalido(
                ["Título cancelado não aceita baixa."]);
        // Original renegociado nunca é baixado (decisão E4,
        // tarefa 2.7): quem recebe a baixa é o título do acordo.
        if (titulo.Status == "renegociado")
            return new RegistrarBaixaResult.Invalido(
                ["Título renegociado não aceita baixa: baixe o " +
                 "título do acordo, na cadeia dele."]);

        // Composição aberta na data da baixa (E3): encargos são
        // recalculados no dia do recebimento, não no dia do
        // lançamento — baixa retroativa abate os encargos da
        // data em que o dinheiro entrou.
        var dadosEncargos = await _repo.ObterDadosEncargosTituloAsync(
            command.IdCliente, titulo.Id, ct);
        if (dadosEncargos is null)
            return new RegistrarBaixaResult.NaoEncontrado();
        var composicao = EncargosAtraso.Calcular(
            dadosEncargos.ValorCentavos,
            dadosEncargos.Vencimento,
            command.DataBaixa.Date,
            new ConfiguracaoEncargos(
                dadosEncargos.MultaPercentual,
                dadosEncargos.JurosMensalPercentual),
            dadosEncargos.Lancamentos);
        if (command.ValorCentavos > composicao.TotalDevidoCentavos)
            return new RegistrarBaixaResult.Invalido(
                [$"Valor acima do saldo devido do título " +
                 $"({RecalculoVigencia.FormatarReais(composicao.TotalDevidoCentavos)}" +
                 (composicao.EncargosCentavos > 0
                     ? $": principal {RecalculoVigencia.FormatarReais(composicao.SaldoPrincipalCentavos)}" +
                       $" + multa {RecalculoVigencia.FormatarReais(composicao.MultaCentavos)}" +
                       $" + juros {RecalculoVigencia.FormatarReais(composicao.JurosCentavos)}"
                     : string.Empty) +
                 "). Excedente não vira baixa."]);

        var contrato = await _repo.BuscarPorIdAsync(
            command.IdCliente, titulo.ContratoId, ct);
        if (contrato is null)
            return new RegistrarBaixaResult.NaoEncontrado();
        // Cancelado não reativa por baixa (decisão E5, tarefa
        // 2.6): a dívida segue visível e cobrável nos títulos,
        // mas o acerto é fora do fluxo de baixa — cliente que
        // volta ganha licença e contrato novos (D1).
        if (contrato.Status == "cancelado")
            return new RegistrarBaixaResult.Invalido(
                ["Contrato cancelado por inadimplência não aceita " +
                 "baixa: a dívida continua registrada nos títulos, " +
                 "mas o contrato não reativa por pagamento."]);

        var decomposicao = EncargosAtraso.Decompor(
            command.ValorCentavos, composicao);
        var quitou = command.ValorCentavos
            == composicao.TotalDevidoCentavos;
        Guid baixaId;
        DateTime vigenciaFim;
        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            baixaId = await _repo.InserirBaixaAsync(
                _uow.Connection, _uow.Transaction,
                titulo.Id, "baixa", command.ValorCentavos,
                command.DataBaixa.Date, command.FormaRecebimento,
                "manual", command.Observacao, command.IdUsuario,
                estornoDeId: null,
                decomposicao.JurosCentavos,
                decomposicao.MultaCentavos,
                decomposicao.PrincipalCentavos, ct);

            var dadosDepois = JsonSerializer.Serialize(new
            {
                BaixaId = baixaId,
                titulo.Numero,
                command.ValorCentavos,
                DataBaixa = command.DataBaixa.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                command.FormaRecebimento,
                SaldoAntesCentavos = composicao.SaldoPrincipalCentavos,
                MultaAbertaCentavos = composicao.MultaCentavos,
                JurosAbertosCentavos = composicao.JurosCentavos,
                TotalDevidoCentavos = composicao.TotalDevidoCentavos,
                AbateuJurosCentavos = decomposicao.JurosCentavos,
                AbateuMultaCentavos = decomposicao.MultaCentavos,
                AbateuPrincipalCentavos = decomposicao.PrincipalCentavos,
                Quitou = quitou,
            });
            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction, contrato.Id, titulo.Id,
                "baixa",
                $"Baixa de {RecalculoVigencia.FormatarReais(command.ValorCentavos)} " +
                $"registrada no título {titulo.Numero} " +
                $"({RecalculoVigencia.FormaTexto(command.FormaRecebimento)}, " +
                $"recebido em {command.DataBaixa:dd/MM/yyyy}).",
                command.IdUsuario, dadosDepois, ct);

            if (quitou)
            {
                await _repo.InserirEventoTrilhaTituloAsync(
                    _uow.Connection, _uow.Transaction, contrato.Id, titulo.Id,
                    "quitacao",
                    $"Título {titulo.Numero} quitado.",
                    command.IdUsuario, dadosDepois, ct);
            }

            await RecalculoVigencia
                .EncerrarConfirmacaoSeBaixaReverteuAsync(
                    _repo, _uow, command.IdCliente,
                    contrato.Id, baixaId, command.IdUsuario,
                    "vendedor", ct);

            vigenciaFim = await RecalculoVigencia.RecalcularAsync(
                _repo, _uow, contrato, command.IdUsuario, ct);
            await _uow.CommitAsync(ct);
        }
        catch (BaixaRejeitadaException ex)
        {
            await _uow.RollbackAsync(ct);
            return new RegistrarBaixaResult.Invalido([ex.Message]);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        // Quitação cancela a cobrança Pix pendente
        // (tarefa 4.3, G1): QR de título pago nunca
        // continua pagável. Passo separado depois do
        // commit — falha do provedor fica registrada
        // e não desfaz a baixa.
        if (quitou && _cobrancasPix is not null)
        {
            await _cobrancasPix.SincronizarTituloAsync(
                command.IdCliente, titulo.Id,
                command.DataBaixa.Date, command.IdUsuario,
                origemAutomatica: false, ct);
        }

        var baixa = await _repo.BuscarBaixaDoVendedorAsync(
            command.IdCliente, baixaId, ct);
        var tituloAtualizado = await _repo.BuscarTituloDoVendedorAsync(
            command.IdCliente, titulo.Id, ct);
        return new RegistrarBaixaResult.Sucesso(new BaixaRegistradaResult(
            baixa!, tituloAtualizado!, vigenciaFim, quitou));
    }
}

public abstract record RegistrarBaixaResult
{
    private RegistrarBaixaResult() { }
    public sealed record Sucesso(BaixaRegistradaResult Resultado)
        : RegistrarBaixaResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : RegistrarBaixaResult;
    public sealed record NaoEncontrado : RegistrarBaixaResult;
    public sealed record ModuloInativo : RegistrarBaixaResult;
}

/// <summary>
/// Estorno de baixa (tarefa 1.4, decisão D5): AdministradorCliente
/// (papel no endpoint), motivo obrigatório, lançamento negativo do
/// valor integral da baixa original — que permanece imutável.
/// Reabre o título e recalcula a vigência dos títulos quitados,
/// desfazendo exatamente o que a baixa fez (T1.4.5), inclusive a
/// decomposição de encargos (tarefa 2.2, decisão E3): o estorno
/// grava a mesma decomposição da baixa original e o sinal vem
/// do tipo, então juros/multa/principal voltam a ficar abertos
/// como estavam antes da baixa.
/// </summary>
public sealed class EstornarBaixaHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly EstornarBaixaValidator _validator = new();

    public EstornarBaixaHandler(IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<EstornarBaixaResult> HandleAsync(
        EstornarBaixaCommand command, CancellationToken ct = default)
    {
        var validacao = await _validator.ValidateAsync(command, ct);
        if (!validacao.IsValid)
            return new EstornarBaixaResult.Invalido(
                validacao.Errors.Select(e => e.ErrorMessage).ToList());

        if (!await _repo.ModuloFinanceiroAtivoAsync(command.IdCliente, ct))
            return new EstornarBaixaResult.ModuloInativo();

        var baixa = await _repo.BuscarBaixaDoVendedorAsync(
            command.IdCliente, command.BaixaId, ct);
        if (baixa is null)
            return new EstornarBaixaResult.NaoEncontrado();
        if (baixa.Tipo != "baixa")
            return new EstornarBaixaResult.Invalido(
                ["Só uma baixa pode ser estornada."]);

        var lancamentos = await _repo.ListarBaixasDoTituloAsync(
            command.IdCliente, baixa.TituloId, ct);
        var jaEstornado = lancamentos
            .Where(l => l.Tipo == "estorno" && l.EstornoDeId == baixa.Id)
            .Sum(l => -l.ValorCentavos);
        if (jaEstornado >= baixa.ValorCentavos)
            return new EstornarBaixaResult.Invalido(
                ["Esta baixa já foi estornada."]);

        var titulo = await _repo.BuscarTituloDoVendedorAsync(
            command.IdCliente, baixa.TituloId, ct);
        var contrato = await _repo.BuscarPorIdAsync(
            command.IdCliente, baixa.ContratoId, ct);
        if (titulo is null || contrato is null)
            return new EstornarBaixaResult.NaoEncontrado();
        if (contrato.Status == "cancelado")
            return new EstornarBaixaResult.Invalido(
                ["Contrato cancelado por inadimplência não aceita " +
                 "estorno: o cancelamento confirmado não reverte " +
                 "pelo fluxo financeiro."]);
        // Estornar baixa de título depois renegociado reabriria
        // o original por trás do acordo (tarefa 2.7): o saldo
        // renegociado já fechou com aquela baixa abatida.
        if (titulo.Status == "renegociado")
            return new EstornarBaixaResult.Invalido(
                ["Título renegociado não aceita estorno: o saldo " +
                 "do acordo já fechou com esta baixa abatida. " +
                 "Renegocie o título do acordo se precisar ajustar."]);

        Guid estornoId;
        DateTime vigenciaFim;
        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            estornoId = await _repo.InserirBaixaAsync(
                _uow.Connection, _uow.Transaction,
                baixa.TituloId, "estorno", -baixa.ValorCentavos,
                // Data do estorno é o "hoje" em America/Sao_Paulo
                // (decisão E7), a mesma referência da composição
                // exibida — data UTC à noite já é amanhã em SP e
                // o lançamento sumiria da leitura do dia.
                ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow),
                baixa.FormaRecebimento,
                "manual", command.Motivo.Trim(), command.IdUsuario,
                estornoDeId: baixa.Id,
                baixa.ValorJurosCentavos,
                baixa.ValorMultaCentavos,
                baixa.ValorPrincipalCentavos,
                // Baixa automática estornada à mão espelha
                // transação e diferença absorvida (G5),
                // para a decomposição continuar fechando.
                baixa.IdTransacaoProvedor,
                baixa.DiferencaToleranciaCentavos, ct);

            var dadosDepois = JsonSerializer.Serialize(new
            {
                EstornoId = estornoId,
                BaixaOriginalId = baixa.Id,
                titulo.Numero,
                ValorCentavos = -baixa.ValorCentavos,
                ReverteuJurosCentavos = baixa.ValorJurosCentavos,
                ReverteuMultaCentavos = baixa.ValorMultaCentavos,
                ReverteuPrincipalCentavos = baixa.ValorPrincipalCentavos,
                Motivo = command.Motivo.Trim(),
            });
            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction, contrato.Id, titulo.Id,
                "estorno",
                $"Estorno de {RecalculoVigencia.FormatarReais(baixa.ValorCentavos)} " +
                $"no título {titulo.Numero}. Motivo: {command.Motivo.Trim()}",
                command.IdUsuario, dadosDepois, ct);

            vigenciaFim = await RecalculoVigencia.RecalcularAsync(
                _repo, _uow, contrato, command.IdUsuario, ct);
            await _uow.CommitAsync(ct);
        }
        catch (BaixaRejeitadaException ex)
        {
            await _uow.RollbackAsync(ct);
            return new EstornarBaixaResult.Invalido([ex.Message]);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var estorno = await _repo.BuscarBaixaDoVendedorAsync(
            command.IdCliente, estornoId, ct);
        var tituloAtualizado = await _repo.BuscarTituloDoVendedorAsync(
            command.IdCliente, titulo.Id, ct);
        return new EstornarBaixaResult.Sucesso(new BaixaRegistradaResult(
            estorno!, tituloAtualizado!, vigenciaFim,
            QuitouTitulo: tituloAtualizado!.Status == "baixado"));
    }
}

public abstract record EstornarBaixaResult
{
    private EstornarBaixaResult() { }
    public sealed record Sucesso(BaixaRegistradaResult Resultado)
        : EstornarBaixaResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : EstornarBaixaResult;
    public sealed record NaoEncontrado : EstornarBaixaResult;
    public sealed record ModuloInativo : EstornarBaixaResult;
}

/// <summary>Histórico de baixas/estornos de um título (1.4).</summary>
public sealed class ListarBaixasTituloHandler
{
    private readonly IContratoRepository _repo;

    public ListarBaixasTituloHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarBaixasTituloResult> HandleAsync(
        Guid idCliente, Guid tituloId, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarBaixasTituloResult.ModuloInativo();

        var titulo = await _repo.BuscarTituloDoVendedorAsync(
            idCliente, tituloId, ct);
        if (titulo is null)
            return new ListarBaixasTituloResult.NaoEncontrado();

        var baixas = await _repo.ListarBaixasDoTituloAsync(
            idCliente, tituloId, ct);
        return new ListarBaixasTituloResult.Sucesso(baixas);
    }
}

public abstract record ListarBaixasTituloResult
{
    private ListarBaixasTituloResult() { }
    public sealed record Sucesso(IReadOnlyList<BaixaResult> Baixas)
        : ListarBaixasTituloResult;
    public sealed record NaoEncontrado : ListarBaixasTituloResult;
    public sealed record ModuloInativo : ListarBaixasTituloResult;
}
