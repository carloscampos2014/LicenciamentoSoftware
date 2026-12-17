using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Migração de periodicidade do vendedor (Fase 5,
/// tarefa 5.6, decisão H7 fechada por Carlos em
/// 16/12/2026): a plataforma lista os contratos
/// elegíveis a partir dos dados reais da carteira e
/// aplica a troca quando o cliente aceita — a mudança
/// vale só do período seguinte e título já gerado
/// nunca muda. O desconto é decisão comercial do
/// vendedor e quem comunica a oferta é ele: nenhum
/// envio de campanha dentro da plataforma.
///
/// Leituras de implementação (A5/A6 da spec, para
/// conferir antes do merge): elegível é o contrato
/// mensal ativo, em dia (sem título vencido com
/// saldo), com pelo menos um período pago e fora do
/// período de teste — campanha é para cliente bom. O
/// vendedor pode pedir a lista com os inelegíveis e
/// os motivos ao lado, e inclui ou exclui contratos
/// da seleção antes de aplicar; aplicar em contrato
/// vencido ou sem período pago incluído de propósito
/// é decisão dele, registrada na trilha, mas contrato
/// em teste, cancelado/encerrado ou que não é mensal
/// não troca. O desconto vira o novo preço do período
/// seguinte no próprio contrato (novo preço unitário
/// mensal + desconto que o acompanha), com trilha do
/// valor antigo, do novo e do motivo "migração de
/// periodicidade" — sem tabela de campanha. A troca
/// fica pendente, no mesmo desenho da redução de
/// quantidade (D6), e entra quando o próximo título é
/// gerado, pelo botão ou pelo job automático; até lá,
/// cancelar a pendência desfaz o registro sem tocar
/// em nada. Com a flag desligada, módulo inativo sem
/// vazar dado (D7). Leitor consulta a lista; aplicar
/// e cancelar são do OperadorCliente, como alterar
/// quantidade. Só lado do vendedor: admin da
/// plataforma intocado.
/// </summary>
public sealed class ListarElegiveisMigracaoHandler
{
    private readonly IContratoRepository _repo;

    public ListarElegiveisMigracaoHandler(
        IContratoRepository repo) => _repo = repo;

    /// <param name="incluirInelegiveis">
    /// True mostra também os mensais ativos que não são
    /// elegíveis, com os motivos, para o vendedor
    /// incluir um deles de propósito (leitura A5).
    /// </param>
    /// <param name="dataReferencia">
    /// Data do cálculo injetável para teste
    /// determinístico; nula usa o "hoje" em
    /// America/Sao_Paulo (decisão E7).
    /// </param>
    public async Task<ListarElegiveisMigracaoResult>
        HandleAsync(
            Guid idCliente,
            bool incluirInelegiveis = false,
            DateTime? dataReferencia = null,
            CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarElegiveisMigracaoResult
                .ModuloInativo();

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(
                DateTimeOffset.UtcNow);
        var dados = await _repo
            .ListarDadosMigracaoPeriodicidadeAsync(
                idCliente, referencia, ct);
        var itens = dados
            .Select(d => MontarItem(d, referencia))
            .Where(item => incluirInelegiveis || item.Elegivel)
            .OrderByDescending(item => item.Elegivel)
            .ThenBy(
                item => item.ClienteNome, StringComparer.Ordinal)
            .ToList();
        return new ListarElegiveisMigracaoResult.Sucesso(itens);
    }

    private static ContratoElegivelMigracaoResult MontarItem(
        DadosContratoMigracaoResult dados, DateTime referencia)
    {
        var motivos = new List<string>();
        if (referencia < dados.DataInicio.Date
                .AddDays(dados.PeriodoTesteDias))
            motivos.Add("em período de teste");
        if (dados.TemTituloVencido)
            motivos.Add("com título vencido");
        if (dados.PeriodosPagos < 1)
            motivos.Add("sem período pago");

        long? valorSeguinte = null;
        if (dados.PeriodicidadePendente is not null
            && dados.PrecoUnitarioPendenteCentavos is { } precoNovo)
        {
            valorSeguinte = CalculoFinanceiro.ValorPeriodoCentavos(
                dados.QuantidadePendente
                    ?? dados.QuantidadeContratada,
                precoNovo,
                CalculoFinanceiro.MesesPorPeriodicidade(
                    dados.PeriodicidadePendente),
                dados.DescontoPendentePercentual ?? 0m);
        }

        return new ContratoElegivelMigracaoResult(
            dados.ContratoId,
            dados.ClienteNome,
            dados.AplicativoTitulo,
            dados.TipoContagem,
            dados.QuantidadeContratada,
            dados.QuantidadePendente,
            dados.PeriodicidadeAtual,
            dados.PrecoUnitarioAtualCentavos,
            dados.DescontoAtualPercentual,
            dados.ValorPeriodoAtualCentavos,
            CalculoFinanceiro.EquivalenteMensalCentavos(
                dados.ValorPeriodoAtualCentavos,
                CalculoFinanceiro.MesesPorPeriodicidade(
                    dados.PeriodicidadeAtual)),
            dados.DataInicio,
            dados.CoberturaFim?.Date.AddDays(1),
            dados.PeriodosPagos,
            motivos.Count == 0,
            motivos,
            dados.PeriodicidadePendente,
            dados.PrecoUnitarioPendenteCentavos,
            dados.DescontoPendentePercentual,
            valorSeguinte);
    }
}

public abstract record ListarElegiveisMigracaoResult
{
    private ListarElegiveisMigracaoResult() { }
    public sealed record Sucesso(
        IReadOnlyList<ContratoElegivelMigracaoResult> Itens)
        : ListarElegiveisMigracaoResult;
    public sealed record ModuloInativo
        : ListarElegiveisMigracaoResult;
}

/// <summary>
/// Registra a troca de periodicidade do contrato como
/// pendente para o próximo período (tarefa 5.6, H7):
/// periodicidade destino, novo preço unitário mensal
/// e desconto são definidos pelo vendedor — a
/// plataforma não decide o desconto nem envia a
/// oferta. Exemplo fechado: mensal de R$ 100,00 em
/// dia vira anual com unitário de R$ 90,00; o título
/// do mês atual continua R$ 100,00 como já nasceu e o
/// período seguinte nasce anual a R$ 1.080,00.
/// Registrar de novo substitui a pendência anterior;
/// cancelar desfaz sem tocar no contrato vigente.
/// </summary>
public sealed class AplicarMigracaoPeriodicidadeHandler
{
    private static readonly string[] PeriodicidadesValidas =
    [
        "mensal", "trimestral", "quadrimestral",
        "semestral", "anual",
    ];

    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public AplicarMigracaoPeriodicidadeHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<AplicarMigracaoPeriodicidadeResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario, Guid contratoId,
            string? periodicidadeDestino,
            long precoUnitarioNovoCentavos,
            decimal descontoNovoPercentual,
            DateTime? dataReferencia = null,
            CancellationToken ct = default)
    {
        if (periodicidadeDestino is null
            || !PeriodicidadesValidas.Contains(
                periodicidadeDestino, StringComparer.Ordinal))
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Periodicidade destino inválida: use mensal, " +
                 "trimestral, quadrimestral, semestral ou anual."]);
        }
        if (precoUnitarioNovoCentavos <= 0)
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Novo preço unitário deve ser maior que zero."]);
        }
        if (descontoNovoPercentual < 0m
            || descontoNovoPercentual > 100m)
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Desconto percentual deve estar entre 0 e 100."]);
        }

        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new AplicarMigracaoPeriodicidadeResult
                .ModuloInativo();

        var contrato = await _repo.BuscarPorIdAsync(
            idCliente, contratoId, ct);
        if (contrato is null)
            return new AplicarMigracaoPeriodicidadeResult
                .NaoEncontrado();

        if (contrato.Status is "cancelado" or "encerrado")
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Contrato cancelado ou encerrado não troca " +
                 "de periodicidade."]);
        }
        if (contrato.Tipo != "assinatura"
            || contrato.Periodicidade != "mensal")
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["A migração parte de contrato mensal ativo; " +
                 "este contrato não é mensal."]);
        }
        if (periodicidadeDestino == contrato.Periodicidade)
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Contrato já está nessa periodicidade."]);
        }
        if (contrato.PrecoUnitarioCentavos is null or <= 0
            || contrato.DataInicio is null)
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Contrato sem preço ou início não troca " +
                 "de periodicidade."]);
        }

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(
                DateTimeOffset.UtcNow);
        if (referencia < contrato.DataInicio.Value.Date
                .AddDays(contrato.PeriodoTesteDias))
        {
            return new AplicarMigracaoPeriodicidadeResult.Invalido(
                ["Contrato em período de teste não troca " +
                 "de periodicidade."]);
        }

        var quantidadeEfetiva = contrato.QuantidadePendente
            ?? contrato.QuantidadeContratada;
        var valorSeguinte = CalculoFinanceiro.ValorPeriodoCentavos(
            quantidadeEfetiva,
            precoUnitarioNovoCentavos,
            CalculoFinanceiro.MesesPorPeriodicidade(
                periodicidadeDestino),
            descontoNovoPercentual);

        var existentes = await _repo.ListarTitulosDoContratoAsync(
            idCliente, contratoId, ct);
        var coberturaFim = existentes
            .Where(t => (t.Tipo == "periodo"
                         || (t.Tipo == "renegociacao"
                             && t.Status != "cancelado"))
                        && t.PeriodoFim is not null)
            .Select(t => t.PeriodoFim!.Value.Date)
            .DefaultIfEmpty()
            .Max();
        DateTime? proximoPeriodoInicio = existentes.Any(t =>
                (t.Tipo == "periodo"
                 || (t.Tipo == "renegociacao"
                     && t.Status != "cancelado"))
                && t.PeriodoFim is not null)
            ? coberturaFim.AddDays(1)
            : null;

        var descricao =
            "Migração de periodicidade registrada: de " +
            $"{contrato.Periodicidade} (" +
            $"{RecalculoVigencia.FormatarReais(contrato.ValorPeriodoCentavos)} " +
            $"por período) para {periodicidadeDestino} (" +
            $"{RecalculoVigencia.FormatarReais(valorSeguinte)} " +
            "por período), valendo do próximo período; " +
            "título já gerado não muda. " +
            "Motivo: migração de periodicidade.";
        var dadosDepois = JsonSerializer.Serialize(new
        {
            PeriodicidadeAntes = contrato.Periodicidade,
            PrecoUnitarioAntesCentavos =
                contrato.PrecoUnitarioCentavos,
            DescontoAntesPercentual =
                contrato.DescontoPercentual,
            ValorPeriodoAntesCentavos =
                contrato.ValorPeriodoCentavos,
            PeriodicidadeDepois = periodicidadeDestino,
            PrecoUnitarioDepoisCentavos =
                precoUnitarioNovoCentavos,
            DescontoDepoisPercentual =
                descontoNovoPercentual,
            ValorPeriodoDepoisCentavos = valorSeguinte,
            Motivo = "migração de periodicidade",
            Efeito = "pendente_proximo_periodo",
        });

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.AtualizarMigracaoPendenteAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                periodicidadeDestino,
                precoUnitarioNovoCentavos,
                descontoNovoPercentual, ct);
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                "migracao_periodicidade", descricao,
                idUsuario, dadosDepois, ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        return new AplicarMigracaoPeriodicidadeResult.Sucesso(
            new MigracaoPeriodicidadeRegistradaResult(
                contrato.Id,
                contrato.Periodicidade,
                periodicidadeDestino,
                contrato.ValorPeriodoCentavos,
                valorSeguinte,
                proximoPeriodoInicio));
    }
}

public abstract record AplicarMigracaoPeriodicidadeResult
{
    private AplicarMigracaoPeriodicidadeResult() { }
    public sealed record Sucesso(
        MigracaoPeriodicidadeRegistradaResult Resultado)
        : AplicarMigracaoPeriodicidadeResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : AplicarMigracaoPeriodicidadeResult;
    public sealed record NaoEncontrado
        : AplicarMigracaoPeriodicidadeResult;
    public sealed record ModuloInativo
        : AplicarMigracaoPeriodicidadeResult;
}

/// <summary>
/// Cancela a troca de periodicidade ainda pendente
/// (tarefa 5.6): o cliente não aceitou ou o vendedor
/// mudou de ideia antes do próximo título nascer —
/// nada vigente muda, a pendência limpa e a trilha
/// registra o cancelamento do registro.
/// </summary>
public sealed class CancelarMigracaoPendenteHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public CancelarMigracaoPendenteHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<CancelarMigracaoPendenteResult>
        HandleAsync(
            Guid idCliente, Guid? idUsuario, Guid contratoId,
            CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new CancelarMigracaoPendenteResult
                .ModuloInativo();

        var contrato = await _repo.BuscarPorIdAsync(
            idCliente, contratoId, ct);
        if (contrato is null)
            return new CancelarMigracaoPendenteResult
                .NaoEncontrado();
        if (contrato.PeriodicidadePendente is null)
        {
            return new CancelarMigracaoPendenteResult.Invalido(
                ["Contrato sem troca de periodicidade " +
                 "pendente para cancelar."]);
        }

        var descricao =
            "Troca de periodicidade pendente para " +
            $"{contrato.PeriodicidadePendente} cancelada " +
            "antes do próximo período; contrato segue " +
            $"{contrato.Periodicidade}. " +
            "Motivo: migração de periodicidade.";
        var dadosDepois = JsonSerializer.Serialize(new
        {
            PeriodicidadeAntes = contrato.Periodicidade,
            PeriodicidadePendenteCancelada =
                contrato.PeriodicidadePendente,
            PrecoUnitarioPendenteCanceladoCentavos =
                contrato.PrecoUnitarioPendenteCentavos,
            DescontoPendenteCanceladoPercentual =
                contrato.DescontoPendentePercentual,
            Motivo = "migração de periodicidade",
            Efeito = "pendente_cancelada",
        });

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.AtualizarMigracaoPendenteAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                null, null, null, ct);
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                "migracao_periodicidade", descricao,
                idUsuario, dadosDepois, ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        return new CancelarMigracaoPendenteResult.Sucesso(
            contrato.Id);
    }
}

public abstract record CancelarMigracaoPendenteResult
{
    private CancelarMigracaoPendenteResult() { }
    public sealed record Sucesso(Guid ContratoId)
        : CancelarMigracaoPendenteResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : CancelarMigracaoPendenteResult;
    public sealed record NaoEncontrado
        : CancelarMigracaoPendenteResult;
    public sealed record ModuloInativo
        : CancelarMigracaoPendenteResult;
}
