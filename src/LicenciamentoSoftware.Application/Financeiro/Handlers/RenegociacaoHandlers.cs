using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.Exceptions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Registrar renegociação (tarefa 2.7, decisão E4): o título
/// original sai do cálculo da régua ao virar "renegociado" —
/// nunca apagado, nunca baixado — e o acordo nasce em título(s)
/// novo(s) do tipo "renegociacao", ligado(s) ao original, nas
/// três formas: novo vencimento (reagendar), parcelamento do
/// atrasado e junção com o período seguinte. Registrar devolve
/// a licença ao estágio normal na hora, sem esperar a primeira
/// parcela; a vigência só anda na quitação do acordo, como
/// título comum. Encargos abertos na data do registro são
/// incorporados por padrão; perdoar parcial ou total é gesto
/// do vendedor no ato, com motivo na trilha. Renegociar título
/// do acordo é permitido (novo acordo sobre o acordo), com a
/// cadeia visível; título já renegociado não renegocia de novo
/// — renegocia-se o acordo. Contrato cancelado/encerrado não
/// renegocia: cancelado não reativa (E5). Se outro título
/// vencido continua segurando a régua (ambiguidade A4), o
/// estágio resultante volta no resultado e na trilha.
/// </summary>
public sealed class RenegociarTituloHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly CobrancaPixService? _cobrancasPix;

    public RenegociarTituloHandler(
        IContratoRepository repo, IUnitOfWork uow,
        CobrancaPixService? cobrancasPix = null)
    {
        _repo = repo;
        _uow = uow;
        _cobrancasPix = cobrancasPix;
    }

    /// <param name="dataReferencia">
    /// Data do registro injetável para teste determinístico;
    /// nula usa o "hoje" em America/Sao_Paulo (decisão E7). A
    /// composição de encargos é a dessa data.
    /// </param>
    public async Task<RenegociarTituloResult> HandleAsync(
        RenegociarTituloCommand command,
        DateTime? dataReferencia = null,
        CancellationToken ct = default)
    {
        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);

        if (command.Forma is not ("reagendar" or "parcelamento" or "juncao"))
            return Invalido(
                "Forma de renegociação inválida: use novo vencimento, " +
                "parcelamento do atrasado ou junção com o período seguinte.");
        if (command.Forma != "juncao" && command.Vencimento is null)
            return Invalido(
                "Vencimento do acordo é obrigatório: quem escolhe é você.");
        if (command.Forma == "parcelamento"
            && command.NumeroParcelas is not (>= 2 and <= 60))
            return Invalido(
                "Parcelamento do atrasado pede de 2 a 60 parcelas.");
        if (command.ValorPerdoadoCentavos < 0)
            return Invalido("Valor perdoado não pode ser negativo.");
        if (command.ValorPerdoadoCentavos > 0
            && string.IsNullOrWhiteSpace(command.MotivoPerdao))
            return Invalido(
                "Perdoar encargos pede o motivo, registrado na trilha.");
        if (command.MotivoPerdao is { Length: > 500 })
            return Invalido(
                "Motivo do perdão deve ter no máximo 500 caracteres.");
        if (command.Vencimento is { } escolhido
            && escolhido.Date < referencia)
            return Invalido(
                "Vencimento do acordo não pode ser anterior a hoje: " +
                "acordo nascendo vencido não devolve o estágio normal.");

        if (!await _repo.ModuloFinanceiroAtivoAsync(command.IdCliente, ct))
            return new RenegociarTituloResult.ModuloInativo();

        var titulo = await _repo.BuscarTituloDoVendedorAsync(
            command.IdCliente, command.TituloId, ct);
        if (titulo is null)
            return new RenegociarTituloResult.NaoEncontrado();
        if (titulo.Status != "aberto")
            return Invalido(titulo.Status switch
            {
                "renegociado" =>
                    "Este título já foi renegociado e não renegocia de " +
                    "novo: renegocie o título do acordo, na cadeia dele.",
                "baixado" =>
                    "Título baixado não renegocia: não há saldo em aberto.",
                _ =>
                    "Título cancelado não renegocia.",
            });

        var contrato = await _repo.BuscarPorIdAsync(
            command.IdCliente, titulo.ContratoId, ct);
        if (contrato is null)
            return new RenegociarTituloResult.NaoEncontrado();
        if (contrato.Status is "cancelado" or "encerrado")
            return Invalido(
                "Contrato cancelado ou encerrado não renegocia: " +
                "cancelado não reativa por acordo (decisão E5); " +
                "cliente que volta ganha licença e contrato novos.");

        // Composição aberta na data do registro (E3/E4): é
        // sobre ela que incorporação e perdão fecham a conta.
        var dadosEncargos = await _repo.ObterDadosEncargosTituloAsync(
            command.IdCliente, titulo.Id, ct);
        if (dadosEncargos is null)
            return new RenegociarTituloResult.NaoEncontrado();
        var composicao = EncargosAtraso.Calcular(
            dadosEncargos.ValorCentavos,
            dadosEncargos.Vencimento,
            referencia,
            new ConfiguracaoEncargos(
                dadosEncargos.MultaPercentual,
                dadosEncargos.JurosMensalPercentual),
            dadosEncargos.Lancamentos);
        if (composicao.SaldoPrincipalCentavos <= 0)
            return Invalido(
                "Título sem saldo de principal em aberto não renegocia.");
        if (command.ValorPerdoadoCentavos > composicao.EncargosCentavos)
            return Invalido(
                $"Perdão de {RecalculoVigencia.FormatarReais(command.ValorPerdoadoCentavos)} " +
                "acima dos encargos abertos de " +
                $"{RecalculoVigencia.FormatarReais(composicao.EncargosCentavos)}: " +
                "perdão abate multa e juros, nunca o principal.");

        var existentes = await _repo.ListarTitulosDoContratoAsync(
            command.IdCliente, contrato.Id, ct);

        var encargosIncorporados = composicao.EncargosCentavos
            - command.ValorPerdoadoCentavos;
        var valorRenegociado = composicao.SaldoPrincipalCentavos
            + encargosIncorporados;

        // Fotografia do acordo: a do título original, para a
        // conta continuar aberta na tela (D4).
        var quantidade = titulo.QuantidadeFotografada
            ?? contrato.QuantidadeContratada;
        var preco = titulo.PrecoUnitarioCentavos
            ?? contrato.PrecoUnitarioCentavos ?? 0;
        var desconto = titulo.DescontoPercentual
            ?? contrato.DescontoPercentual;
        var meses = titulo.MesesFotografados
            ?? CalculoFinanceiro.MesesPorPeriodicidade(
                contrato.Periodicidade);
        var periodoInicio = titulo.PeriodoInicio;
        var periodoFim = titulo.PeriodoFim;

        long valorSeguinte = 0;
        DateTime? seguinteInicio = null;
        DateTime? seguinteFim = null;
        var vencimentoAcordo = command.Vencimento?.Date;
        if (command.Forma == "juncao")
        {
            if (contrato.Tipo == "compra_unica")
                return Invalido(
                    "Compra única não tem período seguinte para juntar: " +
                    "use novo vencimento ou parcelamento do atrasado.");
            if (titulo.Tipo is not ("periodo" or "renegociacao")
                || titulo.PeriodoFim is null)
                return Invalido(
                    "Junção com o período seguinte só vale para título " +
                    "de período (ou acordo dele): use novo vencimento " +
                    "ou parcelamento do atrasado.");

            var mesesContrato = CalculoFinanceiro
                .MesesPorPeriodicidade(contrato.Periodicidade);
            seguinteInicio = titulo.PeriodoFim.Value.Date.AddDays(1);
            seguinteFim = seguinteInicio.Value
                .AddMonths(mesesContrato).AddDays(-1);

            // Período seguinte já cobrado não junta de novo: o
            // acordo duplicaria a cobrança daquele período.
            var seguinteJaCobrado = existentes.Any(t =>
                t.Id != titulo.Id
                && t.Status != "cancelado"
                && t.PeriodoInicio is not null
                && t.PeriodoFim is not null
                && t.PeriodoInicio.Value.Date <= seguinteInicio.Value
                && t.PeriodoFim.Value.Date >= seguinteFim.Value);
            if (seguinteJaCobrado)
                return Invalido(
                    "O período seguinte já tem título gerado e não " +
                    "pode ser juntado de novo: use novo vencimento " +
                    "ou parcelamento do atrasado.");

            // Valor do período seguinte como o próximo título
            // nasceria (D3/D4/D6): redução pendente já entra.
            var quantidadeSeguinte = contrato.QuantidadePendente
                ?? contrato.QuantidadeContratada;
            valorSeguinte = CalculoFinanceiro.ValorPeriodoCentavos(
                quantidadeSeguinte,
                contrato.PrecoUnitarioCentavos ?? 0,
                mesesContrato,
                contrato.DescontoPercentual);
            quantidade = quantidadeSeguinte;
            preco = contrato.PrecoUnitarioCentavos ?? 0;
            desconto = contrato.DescontoPercentual;
            meses += mesesContrato;
            periodoFim = seguinteFim;
            vencimentoAcordo ??= CalculoFinanceiro.DataVencimentoNoMes(
                seguinteInicio.Value.Year,
                seguinteInicio.Value.Month,
                contrato.DiaVencimento ?? 1);
            if (vencimentoAcordo.Value < referencia)
                return Invalido(
                    "Vencimento sugerido do período seguinte já " +
                    "passou: escolha um vencimento a partir de hoje " +
                    "para o acordo nascer a vencer.");
        }

        var valorAcordo = valorRenegociado + valorSeguinte;
        var numeroBase = existentes
            .Where(t => t.Tipo == "renegociacao")
            .Select(t => t.Numero)
            .DefaultIfEmpty(0)
            .Max() + 1;

        List<Titulo> acordo;
        try
        {
            acordo = MontarAcordo(
                command, contrato.Id, titulo.Id, numeroBase,
                valorAcordo, vencimentoAcordo!.Value,
                periodoInicio, periodoFim,
                quantidade, preco, meses, desconto);
        }
        catch (DomainException ex)
        {
            return Invalido(ex.Message);
        }

        int estagioApos = 0;
        var statusApos = "a_vencer";
        int? confirmacaoEncerrada = null;
        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            // Junção gera a cobrança do período seguinte: redução
            // pendente entra nela, como na geração do próximo
            // título (D6), no uso e na cobrança.
            if (command.Forma == "juncao"
                && contrato.QuantidadePendente is { } pendente)
            {
                var mesesContrato = CalculoFinanceiro
                    .MesesPorPeriodicidade(contrato.Periodicidade);
                var valorPeriodo = CalculoFinanceiro
                    .ValorPeriodoCentavos(
                        pendente,
                        contrato.PrecoUnitarioCentavos ?? 0,
                        mesesContrato,
                        contrato.DescontoPercentual);
                await _repo.AtualizarQuantidadeContratoAsync(
                    _uow.Connection, _uow.Transaction, contrato.Id,
                    pendente, valorPeriodo, null, ct);
                if (contrato.TipoContagem is "usuario" or "instalacao")
                {
                    await _repo.AtualizarQuantidadeLicencaAsync(
                        _uow.Connection, _uow.Transaction,
                        contrato.LicencaId, contrato.TipoContagem,
                        pendente, ct);
                }
                await _repo.InserirEventoTrilhaAsync(
                    _uow.Connection, _uow.Transaction, contrato.Id,
                    "reducao",
                    $"Redução pendente aplicada: quantidade de " +
                    $"{contrato.QuantidadeContratada} para {pendente} " +
                    "a partir do período juntado na renegociação.",
                    command.IdUsuario,
                    JsonSerializer.Serialize(new
                    {
                        QuantidadeAntes = contrato.QuantidadeContratada,
                        QuantidadeDepois = pendente,
                        Efeito = "pendente_aplicada",
                    }), ct);
            }

            foreach (var tituloAcordo in acordo)
            {
                await _repo.InserirTituloAsync(
                    _uow.Connection, _uow.Transaction, tituloAcordo, ct);
            }

            var marcou = await _repo.MarcarTituloRenegociadoAsync(
                _uow.Connection, _uow.Transaction, titulo.Id, ct);
            if (!marcou)
            {
                await _uow.RollbackAsync(ct);
                return Invalido(
                    "O título mudou de situação durante o registro; " +
                    "recarregue a tela antes de renegociar.");
            }

            // Fatura substituta do acordo (Fase 3, tarefa
            // 3.4, decisão F5): número novo ligado à fatura
            // original, na mesma transação — uma por título
            // do acordo (parcelamento gera uma por parcela,
            // todas ligadas à original). A original fica
            // imutável e passa a constar renegociada.
            foreach (var tituloAcordo in acordo)
            {
                await _repo.EmitirFaturaAsync(
                    _uow.Connection, _uow.Transaction,
                    tituloAcordo.Id, command.IdUsuario,
                    "renegociacao", ct);
            }

            // Estágio resultante já com o acordo gravado (E1):
            // original fora do cálculo, acordo a vencer não
            // manda; outro vencido pode continuar mandando (A4).
            var dadosRegua = await _repo.ObterDadosReguaTransacaoAsync(
                _uow.Connection, _uow.Transaction,
                command.IdCliente, contrato.Id, ct);
            if (dadosRegua is not null)
            {
                var calculado = ReguaMontagem.Calcular(
                    dadosRegua, referencia);
                estagioApos = calculado.Estagio;
                statusApos = calculado.StatusFinanceiro;

                // Renegociação que tira o atraso encerra o
                // estágio aplicado confirmado na mesma transação
                // (spec seção 4.2), como a baixa faz — o registro
                // vai no evento da renegociação, porque
                // estagio_revertido_baixa é nome da baixa.
                if (dadosRegua.EstagioConfirmado is { } confirmado
                    && calculado.Estagio < confirmado)
                {
                    await _repo.EncerrarConfirmacaoAtivaAsync(
                        _uow.Connection, _uow.Transaction, contrato.Id,
                        "renegociacao_reverteu_estagio", ct);
                    confirmacaoEncerrada = confirmado;
                }
            }

            var dadosDepois = JsonSerializer.Serialize(new
            {
                Forma = command.Forma,
                TituloOriginalId = titulo.Id,
                TituloOriginalNumero = titulo.Numero,
                SaldoPrincipalCentavos =
                    composicao.SaldoPrincipalCentavos,
                MultaCentavos = composicao.MultaCentavos,
                JurosCentavos = composicao.JurosCentavos,
                EncargosIncorporadosCentavos = encargosIncorporados,
                ValorPerdoadoCentavos = command.ValorPerdoadoCentavos,
                MotivoPerdao = command.ValorPerdoadoCentavos > 0
                    ? command.MotivoPerdao!.Trim()
                    : null,
                ValorRenegociadoCentavos = valorRenegociado,
                ValorPeriodoSeguinteCentavos = valorSeguinte,
                PeriodoSeguinteInicio = seguinteInicio?.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                PeriodoSeguinteFim = seguinteFim?.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                TitulosGerados = acordo.Select(t => new
                {
                    t.Id,
                    t.Numero,
                    t.ValorCentavos,
                    Vencimento = t.Vencimento.ToString(
                        "yyyy-MM-dd", CultureInfo.InvariantCulture),
                }).ToList(),
                EstagioCalculadoApos = estagioApos,
                StatusFinanceiroApos = statusApos,
                ConfirmacaoEncerradaEstagio = confirmacaoEncerrada,
                DataReferencia = referencia.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
            await _repo.InserirEventoTrilhaTituloAsync(
                _uow.Connection, _uow.Transaction, contrato.Id, titulo.Id,
                "renegociacao",
                DescricaoTrilha(
                    command, titulo, acordo, composicao,
                    encargosIncorporados, valorRenegociado,
                    valorSeguinte, estagioApos, statusApos,
                    confirmacaoEncerrada),
                command.IdUsuario, dadosDepois, ct);
            await _uow.CommitAsync(ct);
        }
        catch (TituloJaGeradoException)
        {
            await _uow.RollbackAsync(ct);
            return Invalido(
                "Título do acordo já gerado em outro registro; " +
                "recarregue a tela antes de renegociar.");
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        // Pix do acordo (tarefa 4.3, G1/G2): a cobrança
        // do original cancela e cada título do acordo
        // com vencimento futuro nasce com Pix novo,
        // válido até o vencimento dele. Passo separado
        // depois do commit — falha do provedor fica
        // registrada e o job tenta de novo, sem desfazer
        // a renegociação.
        if (_cobrancasPix is not null)
        {
            await _cobrancasPix.SincronizarTituloAsync(
                command.IdCliente, titulo.Id, referencia,
                command.IdUsuario,
                origemAutomatica: false, ct);
            foreach (var tituloAcordo in acordo)
            {
                var faturaAcordo = await _repo
                    .BuscarFaturaDoTituloAsync(
                        command.IdCliente, tituloAcordo.Id, ct);
                if (faturaAcordo is not null)
                {
                    await _cobrancasPix.GarantirAsync(
                        command.IdCliente, faturaAcordo,
                        referencia, command.IdUsuario,
                        origemAutomatica: false, ct);
                }
            }
        }

        var gravados = await _repo.ListarTitulosDoContratoAsync(
            command.IdCliente, contrato.Id, ct);
        var idsAcordo = acordo.Select(t => t.Id).ToHashSet();
        var original = gravados.FirstOrDefault(t => t.Id == titulo.Id)
            ?? titulo with { Status = "renegociado" };
        var titulosAcordo = gravados
            .Where(t => idsAcordo.Contains(t.Id))
            .OrderBy(t => t.Numero)
            .ToList();
        return new RenegociarTituloResult.Sucesso(
            new RenegociacaoRegistradaResult(
                original,
                titulosAcordo,
                command.Forma,
                composicao.SaldoPrincipalCentavos,
                composicao.MultaCentavos,
                composicao.JurosCentavos,
                encargosIncorporados,
                command.ValorPerdoadoCentavos,
                valorRenegociado,
                valorSeguinte,
                estagioApos,
                statusApos,
                confirmacaoEncerrada));
    }

    private static List<Titulo> MontarAcordo(
        RenegociarTituloCommand command,
        Guid contratoId,
        Guid tituloOrigemId,
        int numeroBase,
        long valorAcordo,
        DateTime vencimento,
        DateTime? periodoInicio,
        DateTime? periodoFim,
        int quantidade,
        long preco,
        int meses,
        decimal desconto)
    {
        if (command.Forma != "parcelamento")
        {
            return
            [
                Titulo.GerarRenegociacao(
                    contratoId, numeroBase, tituloOrigemId,
                    valorAcordo, vencimento, periodoInicio, periodoFim,
                    quantidade, preco, meses, desconto),
            ];
        }

        // Parcelas mensais a partir do primeiro vencimento
        // escolhido, resto dos centavos na primeira (padrão D4);
        // meses seguintes no mesmo dia, com clamp em mês curto.
        var parcelas = command.NumeroParcelas!.Value;
        var valores = CalculoFinanceiro.ParcelasCompraUnica(
            valorAcordo, parcelas);
        var titulos = new List<Titulo>(parcelas);
        for (var i = 0; i < parcelas; i++)
        {
            var mes = vencimento.Date.AddMonths(i);
            var vencimentoParcela = i == 0
                ? vencimento.Date
                : CalculoFinanceiro.DataVencimentoNoMes(
                    mes.Year, mes.Month, vencimento.Day);
            titulos.Add(Titulo.GerarRenegociacao(
                contratoId, numeroBase + i, tituloOrigemId,
                valores[i], vencimentoParcela,
                periodoInicio, periodoFim,
                quantidade, preco, meses, desconto));
        }
        return titulos;
    }

    private static string DescricaoTrilha(
        RenegociarTituloCommand command,
        TituloResult titulo,
        List<Titulo> acordo,
        ComposicaoDevido composicao,
        long encargosIncorporados,
        long valorRenegociado,
        long valorSeguinte,
        int estagioApos,
        string statusApos,
        int? confirmacaoEncerrada)
    {
        var formaTexto = command.Forma switch
        {
            "parcelamento" =>
                $"parcelamento em {acordo.Count} parcelas",
            "juncao" => "junção com o período seguinte",
            _ => "novo vencimento",
        };
        var descricao =
            $"Renegociação do título {titulo.Numero} ({formaTexto}): " +
            $"principal {RecalculoVigencia.FormatarReais(composicao.SaldoPrincipalCentavos)} + " +
            $"multa {RecalculoVigencia.FormatarReais(composicao.MultaCentavos)} + " +
            $"juros {RecalculoVigencia.FormatarReais(composicao.JurosCentavos)}; " +
            $"encargos incorporados de " +
            $"{RecalculoVigencia.FormatarReais(encargosIncorporados)}";
        if (command.ValorPerdoadoCentavos > 0)
        {
            descricao +=
                $", perdão de " +
                $"{RecalculoVigencia.FormatarReais(command.ValorPerdoadoCentavos)} " +
                $"registrado (motivo: {command.MotivoPerdao!.Trim()})";
        }
        descricao +=
            $"; valor renegociado de " +
            $"{RecalculoVigencia.FormatarReais(valorRenegociado)}";
        if (valorSeguinte > 0)
        {
            descricao +=
                $" juntado ao período seguinte de " +
                $"{RecalculoVigencia.FormatarReais(valorSeguinte)}";
        }
        descricao +=
            $". Título original marcado renegociado; acordo no(s) " +
            $"título(s) {string.Join(", ", acordo.Select(t => t.Numero.ToString(CultureInfo.InvariantCulture)))} " +
            $"vencendo {string.Join(", ", acordo.Select(t => t.Vencimento.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)))}. " +
            "Vigência só anda na quitação do acordo.";
        descricao += estagioApos == 0
            ? " Estágio voltou ao normal no registro."
            : $" Atenção: outro título vencido mantém o estágio " +
              $"{estagioApos} ({statusApos}) depois do registro.";
        if (confirmacaoEncerrada is not null)
        {
            descricao +=
                $" Confirmação do estágio {confirmacaoEncerrada} " +
                "encerrada pela renegociação.";
        }
        return descricao;
    }

    private static RenegociarTituloResult.Invalido Invalido(string erro) =>
        new([erro]);
}

public abstract record RenegociarTituloResult
{
    private RenegociarTituloResult() { }
    public sealed record Sucesso(RenegociacaoRegistradaResult Resultado)
        : RenegociarTituloResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : RenegociarTituloResult;
    public sealed record NaoEncontrado : RenegociarTituloResult;
    public sealed record ModuloInativo : RenegociarTituloResult;
}
