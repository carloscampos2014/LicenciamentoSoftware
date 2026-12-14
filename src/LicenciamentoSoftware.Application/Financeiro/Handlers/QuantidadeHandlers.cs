using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Application.Financeiro.Validators;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.Exceptions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Ampliação e redução de quantidade (tarefa 1.5, decisões
/// 0.3/D6). A regra de cobrança é a gravada no contrato, escolha
/// do vendedor — nunca uma regra única da plataforma:
///
/// - Ampliação libera o uso na hora: quantidade do contrato e da
///   licença sobem no registro, e o valor do período é
///   recalculado. Cobrança A2 (sugestão): nenhum título no ciclo,
///   o próximo já nasce com a quantidade nova. Cobrança A1:
///   título pro-rata do delta, proporcional aos dias restantes
///   do período corrente — só quando esse período já tem título
///   gerado; sem título do período, o próximo nasce com a
///   quantidade nova e cobrar pro-rata duplicaria.
/// - Compra única: assento/máquina novo é uma compra única nova
///   do delta (título de parcela avulsa, valor integral).
///   Redução não entra: o que foi comprado é definitivo, e
///   devolução é a política 0.4 no cancelamento (Fase 2).
/// - Redução só vale do período seguinte, no uso e na cobrança:
///   fica como quantidade pendente e entra quando o próximo
///   título é gerado (GerarProximoTituloHandler aplica), sem
///   recalcular período pago nem título gerado. Ampliar com
///   redução pendente cancela a pendência; voltar à quantidade
///   vigente também cancela.
///
/// Toda mudança grava evento de trilha com antes/depois na mesma
/// transação (seção 4.7). Flag desligada ou contrato de outro
/// vendedor: indisponível, sem vazar dado (D7).
///
/// Efeito por instalação (tarefa 2.4): ampliação é recusada do
/// estágio 2 (tolerância) da régua em diante — não dá para
/// contratar mais assentos/instalações devendo. Redução e
/// cancelamento de pendência seguem permitidos; uso já
/// contratado não é cortado antes da suspensão. O estágio é o
/// calculado na leitura (E1) na data da alteração informada
/// (nula = hoje em America/Sao_Paulo, E7); quitado o título
/// que manda, a ampliação volta a ser aceita na leitura
/// seguinte, sem ninguém mexer no contrato.
/// </summary>
public sealed class AlterarQuantidadeHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly AlterarQuantidadeValidator _validator = new();

    public AlterarQuantidadeHandler(IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<AlterarQuantidadeResult> HandleAsync(
        AlterarQuantidadeCommand command, CancellationToken ct = default)
    {
        var validacao = await _validator.ValidateAsync(command, ct);
        if (!validacao.IsValid)
            return new AlterarQuantidadeResult.Invalido(
                validacao.Errors.Select(e => e.ErrorMessage).ToList());

        if (!await _repo.ModuloFinanceiroAtivoAsync(command.IdCliente, ct))
            return new AlterarQuantidadeResult.ModuloInativo();

        var contrato = await _repo.BuscarPorIdAsync(
            command.IdCliente, command.ContratoId, ct);
        if (contrato is null)
            return new AlterarQuantidadeResult.NaoEncontrado();

        if (contrato.Status is "cancelado" or "encerrado")
            return new AlterarQuantidadeResult.Invalido(
                ["Contrato cancelado ou encerrado não altera quantidade."]);
        if (contrato.PrecoUnitarioCentavos is null or <= 0
            || contrato.DataInicio is null
            || contrato.TipoContagem is not ("usuario" or "instalacao"))
            return new AlterarQuantidadeResult.Invalido(
                ["Contrato sem preço, início ou tipo de contagem não altera quantidade."]);

        var vigente = contrato.QuantidadeContratada;
        var pendente = contrato.QuantidadePendente;
        var nova = command.QuantidadeNova;
        var data = (command.Data ?? DateTime.UtcNow).Date;
        var motivo = string.IsNullOrWhiteSpace(command.Motivo)
            ? null
            : command.Motivo.Trim();

        // Sem mudança: só faz sentido para cancelar a pendência.
        if (nova == vigente && pendente is null)
            return new AlterarQuantidadeResult.Invalido(
                ["Quantidade nova é igual à quantidade vigente."]);
        if (nova < vigente && pendente == nova)
            return new AlterarQuantidadeResult.Invalido(
                ["Essa redução já está registrada como pendente."]);
        if (nova < vigente && contrato.Tipo == "compra_unica")
            return new AlterarQuantidadeResult.Invalido(
                ["Compra única não reduz quantidade: o assento/instalação comprado é definitivo."]);

        // Ampliação devendo não entra (tarefa 2.4): do estágio
        // 2 da régua em diante, recusa com o motivo financeiro.
        // Sem dados de régua legíveis, mantém o comportamento
        // anterior à tarefa.
        if (nova > vigente)
        {
            var dadosRegua = await _repo.ObterDadosReguaAsync(
                command.IdCliente, command.ContratoId, ct);
            if (dadosRegua is not null)
            {
                var referencia = command.Data?.Date
                    ?? ReguaInadimplencia.DataReferencia(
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
                if (calculado.Estagio >= 2)
                    return new AlterarQuantidadeResult.Invalido(
                        [$"Ampliação recusada: contrato em estágio " +
                         $"{calculado.Estagio} ({calculado.StatusFinanceiro}) " +
                         "da régua de inadimplência, com " +
                         $"{calculado.DiasAtraso} dia(s) de atraso. " +
                         "Regularize o título vencido para ampliar a " +
                         "quantidade; redução continua permitida."]);
            }
        }

        var existentes = await _repo.ListarTitulosDoContratoAsync(
            command.IdCliente, command.ContratoId, ct);

        Titulo? tituloGerado = null;
        string tipoAlteracao;
        string efeito;
        int quantidadeDepois;
        int? pendenteDepois;
        string descricao;

        try
        {
            if (nova > vigente)
            {
                tipoAlteracao = "ampliacao";
                quantidadeDepois = nova;
                pendenteDepois = null;
                (tituloGerado, efeito) = MontarCobrancaAmpliacao(
                    contrato, existentes, nova - vigente, data,
                    command.VencimentoTitulo);
                descricao =
                    $"Quantidade ampliada de {vigente} para {nova} " +
                    $"({Unidade(contrato.TipoContagem)}), uso liberado na hora. " +
                    TextoEfeito(efeito, tituloGerado);
            }
            else if (nova == vigente)
            {
                // Voltar à vigente cancela a redução pendente.
                tipoAlteracao = "reducao";
                quantidadeDepois = vigente;
                pendenteDepois = null;
                efeito = "pendente_cancelada";
                descricao =
                    $"Redução pendente para {pendente} cancelada; " +
                    $"quantidade segue {vigente} ({Unidade(contrato.TipoContagem)}).";
            }
            else
            {
                tipoAlteracao = "reducao";
                quantidadeDepois = vigente;
                pendenteDepois = nova;
                efeito = "pendente_proximo_periodo";
                descricao =
                    $"Quantidade reduzida de {vigente} para {nova} " +
                    $"({Unidade(contrato.TipoContagem)}), valendo do próximo " +
                    "período, no uso e na cobrança.";
            }
        }
        catch (DomainException ex)
        {
            return new AlterarQuantidadeResult.Invalido([ex.Message]);
        }

        if (motivo is not null)
            descricao += $" Motivo: {motivo}";

        var meses = CalculoFinanceiro.MesesPorPeriodicidade(contrato.Periodicidade);
        var valorPeriodo = CalculoFinanceiro.ValorPeriodoCentavos(
            quantidadeDepois, contrato.PrecoUnitarioCentavos.Value,
            meses, contrato.DescontoPercentual);

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.AtualizarQuantidadeContratoAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                quantidadeDepois, valorPeriodo, pendenteDepois, ct);

            // Uso: ampliação sobe a licença na hora (D6). Redução
            // pendente não toca a licença até o próximo título.
            if (quantidadeDepois != vigente)
            {
                await _repo.AtualizarQuantidadeLicencaAsync(
                    _uow.Connection, _uow.Transaction, contrato.LicencaId,
                    contrato.TipoContagem, quantidadeDepois, ct);
            }

            if (tituloGerado is not null)
            {
                await GeracaoTitulos.InserirComTrilhaAsync(
                    _repo, _uow, [tituloGerado], command.IdUsuario, "manual", ct);
            }

            var dadosDepois = JsonSerializer.Serialize(new
            {
                QuantidadeAntes = vigente,
                QuantidadeDepois = quantidadeDepois,
                QuantidadePendenteAntes = pendente,
                QuantidadePendenteDepois = pendenteDepois,
                Data = data.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Motivo = motivo,
                Efeito = efeito,
                TituloGeradoId = tituloGerado?.Id,
                TituloGeradoValorCentavos = tituloGerado?.ValorCentavos,
            });
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                tipoAlteracao, descricao, command.IdUsuario,
                dadosDepois, ct);

            await _uow.CommitAsync(ct);
        }
        catch (TituloJaGeradoException)
        {
            await _uow.RollbackAsync(ct);
            return new AlterarQuantidadeResult.Conflito();
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var atualizado = await _repo.BuscarPorIdAsync(
            command.IdCliente, command.ContratoId, ct);
        TituloResult? tituloResult = null;
        if (tituloGerado is not null)
        {
            tituloResult = (await _repo.ListarTitulosDoContratoAsync(
                    command.IdCliente, command.ContratoId, ct))
                .FirstOrDefault(t => t.Id == tituloGerado.Id);
        }

        return new AlterarQuantidadeResult.Sucesso(
            new QuantidadeAlteradaResult(
                atualizado!, tipoAlteracao, vigente, quantidadeDepois,
                pendenteDepois, tituloResult, efeito));
    }

    /// <summary>
    /// Cobrança da ampliação conforme a regra gravada (0.3):
    /// A2 não gera título; A1 gera pro-rata dos dias restantes
    /// do período corrente quando ele já tem título de período;
    /// compra única gera a parcela avulsa do delta. Pro-rata que
    /// arredonda para zero não gera título — nada a cobrar.
    /// </summary>
    private static (Titulo? Titulo, string Efeito) MontarCobrancaAmpliacao(
        ContratoDetalheResult contrato,
        IReadOnlyList<TituloResult> existentes,
        int delta,
        DateTime data,
        DateTime? vencimentoEscolhido)
    {
        var vencimento = (vencimentoEscolhido ?? data).Date;
        var preco = contrato.PrecoUnitarioCentavos!.Value;

        if (contrato.Tipo == "compra_unica")
        {
            var numero = existentes
                .Where(t => t.Tipo == "parcela_compra_unica")
                .Select(t => t.Numero)
                .DefaultIfEmpty(0)
                .Max() + 1;
            var parcela = Titulo.GerarParcelaAmpliacaoCompraUnica(
                contrato.Id, numero, vencimento, delta, preco,
                contrato.DescontoPercentual);
            return parcela.ValorCentavos > 0
                ? (parcela, "imediata_compra_unica")
                : (null, "imediata_compra_unica");
        }

        if (contrato.RegraAmpliacao != "pro_rata")
            return (null, "imediata_proximo_titulo");

        var meses = CalculoFinanceiro.MesesPorPeriodicidade(contrato.Periodicidade);
        var (periodoInicio, periodoFim) = CalculoFinanceiro.PeriodoCorrente(
            contrato.DataInicio!.Value, meses, data);

        var periodoJaTemTitulo = existentes.Any(t =>
            t.Tipo == "periodo"
            && t.PeriodoInicio?.Date == periodoInicio);
        if (!periodoJaTemTitulo)
        {
            // O título do período ainda vai nascer — já nasce com
            // a quantidade nova; pro-rata duplicaria a cobrança.
            return (null, "imediata_proximo_titulo");
        }

        var diasPeriodo = (periodoFim - periodoInicio).Days + 1;
        var diasRestantes = (periodoFim - data).Days + 1;
        if (diasRestantes < 1)
            return (null, "imediata_proximo_titulo");
        if (diasRestantes > diasPeriodo)
            diasRestantes = diasPeriodo;

        var numeroProRata = existentes
            .Where(t => t.Tipo == "pro_rata")
            .Select(t => t.Numero)
            .DefaultIfEmpty(0)
            .Max() + 1;
        var proRata = Titulo.GerarProRata(
            contrato.Id, numeroProRata, periodoInicio, periodoFim,
            vencimento, delta, preco, meses,
            contrato.DescontoPercentual, diasRestantes, diasPeriodo);
        return proRata.ValorCentavos > 0
            ? (proRata, "imediata_pro_rata")
            : (null, "imediata_pro_rata");
    }

    private static string Unidade(string? tipoContagem)
        => tipoContagem == "instalacao" ? "instalações" : "usuários";

    private static string TextoEfeito(string efeito, Titulo? titulo) => efeito switch
    {
        "imediata_pro_rata" when titulo is not null =>
            $"Cobrança pro-rata dos dias restantes: título de " +
            $"{RecalculoVigencia.FormatarReais(titulo.ValorCentavos)}.",
        "imediata_pro_rata" =>
            "Pro-rata dos dias restantes arredondou para zero; nenhum título gerado.",
        "imediata_compra_unica" when titulo is not null =>
            $"Nova compra do delta: título de " +
            $"{RecalculoVigencia.FormatarReais(titulo.ValorCentavos)}.",
        "imediata_compra_unica" =>
            "Valor do delta arredondou para zero; nenhum título gerado.",
        _ => "Cobrança só no próximo título, já com a quantidade nova.",
    };
}

public abstract record AlterarQuantidadeResult
{
    private AlterarQuantidadeResult() { }
    public sealed record Sucesso(QuantidadeAlteradaResult Resultado)
        : AlterarQuantidadeResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : AlterarQuantidadeResult;
    public sealed record NaoEncontrado : AlterarQuantidadeResult;
    public sealed record Conflito : AlterarQuantidadeResult;
    public sealed record ModuloInativo : AlterarQuantidadeResult;
}
