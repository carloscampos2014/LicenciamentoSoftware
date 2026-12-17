using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Régua de inadimplência do contrato (tarefas 2.1 e 2.6,
/// decisões E1/E7; Fase 5, tarefa 5.4, decisão H2): o estágio
/// calculado é função pura na leitura; o aplicado é o efeito
/// que já vale — restrito (3) e suspenso (4) automáticos para
/// todos, aplicados pelo job das 00:55 depois do aviso de
/// tolerância, sem flag nem confirmação do vendedor; o
/// cancelamento (5) sempre pede confirmação. Com a flag
/// desligada, módulo inativo sem vazar dado algum (decisão
/// D7). Leitor consulta.
/// </summary>
public sealed class ObterReguaContratoHandler
{
    private readonly IContratoRepository _repo;

    public ObterReguaContratoHandler(IContratoRepository repo) => _repo = repo;

    /// <param name="dataReferencia">
    /// Data do cálculo injetável para teste determinístico;
    /// nula usa o "hoje" em America/Sao_Paulo (decisão E7).
    /// </param>
    public async Task<ObterReguaResult> HandleAsync(
        Guid idCliente, Guid contratoId,
        DateTime? dataReferencia = null,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ObterReguaResult.ModuloInativo();

        var dados = await _repo.ObterDadosReguaAsync(
            idCliente, contratoId, ct);
        if (dados is null)
            return new ObterReguaResult.NaoEncontrado();

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        return new ObterReguaResult.Sucesso(
            ReguaMontagem.Montar(contratoId, dados, referencia));
    }
}

public abstract record ObterReguaResult
{
    private ObterReguaResult() { }
    public sealed record Sucesso(ReguaContratoResult Regua)
        : ObterReguaResult;
    public sealed record NaoEncontrado : ObterReguaResult;
    public sealed record ModuloInativo : ObterReguaResult;
}

/// <summary>
/// Lista de inadimplência do vendedor (tarefa 2.6): contratos em
/// estágio calculado maior ou igual a 1, do mais grave ao mais
/// leve, com calculado/aplicado, devido com encargos abertos e
/// o selo de aguardando confirmação (só o cancelamento, desde
/// a tarefa 5.4/H2). Desde a tarefa 3.3 a
/// lista também mostra o último aviso automático de cada
/// contrato — falha/supressão visíveis (decisão F7).
/// </summary>
public sealed class ListarInadimplenciaHandler
{
    private readonly IContratoRepository _repo;

    public ListarInadimplenciaHandler(IContratoRepository repo) =>
        _repo = repo;

    public async Task<ListarInadimplenciaResult> HandleAsync(
        Guid idCliente,
        DateTime? dataReferencia = null,
        CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarInadimplenciaResult.ModuloInativo();

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        var contratos = await _repo.ListarDadosReguaContratosAsync(
            idCliente, ct);
        var itens = contratos
            .Select(dados => ReguaMontagem.MontarItem(dados, referencia))
            .Where(item => item.EstagioCalculado >= 1)
            .OrderByDescending(item => item.EstagioCalculado)
            .ThenByDescending(item => item.DiasAtraso)
            .ThenBy(item => item.ClienteNome, StringComparer.Ordinal)
            .ToList();

        // Último aviso automático de cada contrato (tarefa
        // 3.3, decisão F7): falha/supressão visíveis na
        // tela para o vendedor cobrar pelo canal dele.
        var ultimos = await _repo.ListarUltimosAvisosAsync(
                idCliente,
                itens.Select(item => item.ContratoId).ToList(), ct)
            ?? [];
        if (ultimos.Count > 0)
        {
            var porContrato = ultimos.ToDictionary(
                aviso => aviso.ContratoId);
            itens = itens
                .Select(item => porContrato.TryGetValue(
                        item.ContratoId, out var aviso)
                    ? item with
                    {
                        UltimoAvisoMarco = aviso.Marco,
                        UltimoAvisoResultado = aviso.Resultado,
                        UltimoAvisoMotivo = aviso.Motivo,
                        UltimoAvisoEm = aviso.CriadoEm,
                    }
                    : item)
                .ToList();
        }
        return new ListarInadimplenciaResult.Sucesso(itens);
    }
}

public abstract record ListarInadimplenciaResult
{
    private ListarInadimplenciaResult() { }
    public sealed record Sucesso(
        IReadOnlyList<InadimplenciaItemResult> Itens)
        : ListarInadimplenciaResult;
    public sealed record ModuloInativo : ListarInadimplenciaResult;
}

/// <summary>
/// Confirmação do vendedor nos estágios duros (tarefa 2.6,
/// decisões E1/E5; Fase 5, tarefa 5.4, decisão H2): desde a
/// H2, restrito (3) e suspenso (4) são automáticos para
/// todos, aplicados pelo job das 00:55 depois do aviso de
/// tolerância — confirmar 3/4 não é mais a porta de entrada
/// do estágio e vira no-op de compatibilidade: devolve a
/// régua atual sem gravar nada (já aplicado pelo job, ou
/// aguardando o job/aviso), para tela e API antigas não
/// quebrarem. Só o cancelamento (5) pede clique — sempre,
/// porque não tem reativação simples (H5): grava o estágio
/// aplicado com autor, data e motivo obrigatório na mesma
/// transação do evento de trilha, encerra o contrato como
/// cancelado, registra a devolução proporcional a acertar
/// fora da plataforma (E5) e mantém os títulos abertos
/// devidos e visíveis; baixa em contrato cancelado é
/// recusada.
/// </summary>
public sealed class ConfirmarEstagioHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public ConfirmarEstagioHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<ConfirmarEstagioResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid contratoId,
        int estagio, string? motivo,
        DateTime? dataReferencia = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(motivo))
            return new ConfirmarEstagioResult.Invalido(
                ["Motivo da confirmação é obrigatório."]);
        if (estagio is < 3 or > 5)
            return new ConfirmarEstagioResult.Invalido(
                ["Só estágio duro (3 restrito, 4 suspenso, 5 cancelado) pede confirmação."]);

        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ConfirmarEstagioResult.ModuloInativo();

        var dados = await _repo.ObterDadosReguaAsync(
            idCliente, contratoId, ct);
        if (dados is null)
            return new ConfirmarEstagioResult.NaoEncontrado();
        if (dados.StatusContrato is "cancelado" or "encerrado")
            return new ConfirmarEstagioResult.Invalido(
                ["Contrato cancelado ou encerrado não confirma estágio."]);

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        var calculado = ReguaMontagem.Calcular(dados, referencia);
        if (calculado.Estagio != estagio)
            return new ConfirmarEstagioResult.Invalido(
                [$"Estágio calculado atual é {calculado.Estagio} " +
                 $"({calculado.StatusFinanceiro}); recarregue a tela " +
                 "antes de confirmar."]);
        if (estagio < 5)
        {
            // H2: restrito/suspenso são automáticos para
            // todos. Confirmar 3/4 é no-op de compatibilidade
            // — devolve a régua como está, sem gravar
            // confirmação nem trilha: quem aplica é o job
            // das 00:55, depois do aviso de tolerância, e o
            // clique não antecipa nem segura o estágio.
            var atual = await new ObterReguaContratoHandler(_repo)
                .HandleAsync(idCliente, contratoId, referencia, ct);
            return atual is ObterReguaResult.Sucesso sucessoAtual
                ? new ConfirmarEstagioResult.Sucesso(
                    sucessoAtual.Regua)
                : new ConfirmarEstagioResult.NaoEncontrado();
        }
        if ((dados.EstagioConfirmado ?? 0) >= estagio)
            return new ConfirmarEstagioResult.Invalido(
                ["Este estágio já está confirmado e aplicado."]);

        long? devolucaoCentavos = null;
        if (estagio == 5)
        {
            var cancelamento = await _repo.ObterDadosCancelamentoAsync(
                idCliente, contratoId, ct);
            if (cancelamento is null)
                return new ConfirmarEstagioResult.NaoEncontrado();
            var (inicio, fimExclusivo) = HorizonteDevolucao(
                cancelamento, referencia);
            devolucaoCentavos = DevolucaoProporcional.CalcularCentavos(
                cancelamento.PoliticaDevolucao,
                cancelamento.TotalPagoPrincipalCentavos,
                inicio, fimExclusivo, referencia);
        }

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            // Confirmação anterior menor é encerrada: vale a mais
            // recente, e o histórico fica na tabela e na trilha.
            await _repo.EncerrarConfirmacaoAtivaAsync(
                _uow.Connection, _uow.Transaction, contratoId,
                "substituida_por_confirmacao_maior", ct);
            await _repo.InserirConfirmacaoEstagioAsync(
                _uow.Connection, _uow.Transaction, contratoId,
                estagio, idUsuario, motivo.Trim(),
                devolucaoCentavos, ct: ct);

            if (estagio == 5)
            {
                await _repo.AtualizarStatusContratoAsync(
                    _uow.Connection, _uow.Transaction, contratoId,
                    "cancelado", ct);
            }

            var dadosDepois = JsonSerializer.Serialize(new
            {
                EstagioConfirmado = estagio,
                StatusFinanceiro = calculado.StatusFinanceiro,
                DiasAtraso = calculado.DiasAtraso,
                ModoAplicacaoEstagios = dados.ModoAplicacaoEstagios,
                Motivo = motivo.Trim(),
                DevolucaoProporcionalCentavos = devolucaoCentavos,
                DataReferencia = referencia.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
            });
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contratoId,
                estagio == 5
                    ? "cancelamento_inadimplencia"
                    : "estagio_confirmado",
                estagio == 5
                    ? "Contrato cancelado por inadimplência, confirmado " +
                      $"pelo vendedor. Motivo: {motivo.Trim()} " +
                      "Devolução proporcional registrada: " +
                      $"{RecalculoVigencia.FormatarReais(devolucaoCentavos ?? 0)} " +
                      "a acertar fora da plataforma; títulos abertos " +
                      "continuam devidos."
                    : $"Estágio {estagio} ({calculado.StatusFinanceiro}) " +
                      $"confirmado pelo vendedor. Motivo: {motivo.Trim()}",
                idUsuario, dadosDepois, ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var regua = await new ObterReguaContratoHandler(_repo)
            .HandleAsync(idCliente, contratoId, referencia, ct);
        return regua is ObterReguaResult.Sucesso sucesso
            ? new ConfirmarEstagioResult.Sucesso(sucesso.Regua)
            : new ConfirmarEstagioResult.NaoEncontrado();
    }

    private static (DateTime Inicio, DateTime FimExclusivo)
        HorizonteDevolucao(
            DadosCancelamentoResult cancelamento, DateTime referencia)
    {
        if (cancelamento.Tipo == "compra_unica")
        {
            var meses = Math.Max(cancelamento.NumeroParcelas ?? 1, 1);
            return (cancelamento.DataInicio.Date,
                cancelamento.DataInicio.Date.AddMonths(meses));
        }
        var mesesPeriodo = CalculoFinanceiro.MesesPorPeriodicidade(
            cancelamento.Periodicidade);
        var (inicio, fim) = CalculoFinanceiro.PeriodoCorrente(
            cancelamento.DataInicio, mesesPeriodo, referencia);
        return (inicio, fim.AddDays(1));
    }
}

public abstract record ConfirmarEstagioResult
{
    private ConfirmarEstagioResult() { }
    public sealed record Sucesso(ReguaContratoResult Regua)
        : ConfirmarEstagioResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : ConfirmarEstagioResult;
    public sealed record NaoEncontrado : ConfirmarEstagioResult;
    public sealed record ModuloInativo : ConfirmarEstagioResult;
}

/// <summary>
/// Reversão de confirmação sem baixa (tarefa 2.6, teste
/// T2.6.3): só AdministradorCliente (papel no endpoint), com
/// motivo obrigatório. O estágio calculado continua exibido;
/// o efeito duro deixa de valer até a próxima rodada do job
/// das 00:55 reaplicar o 3/4 (H2 — reverter não é
/// interruptor, é uma pausa registrada com motivo).
/// Cancelamento confirmado não reverte: contrato cancelado não
/// reativa por clique nem por baixa — cliente que volta ganha
/// licença e contrato novos (decisões D1/E5).
/// </summary>
public sealed class ReverterConfirmacaoHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;

    public ReverterConfirmacaoHandler(
        IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
    }

    public async Task<ConfirmarEstagioResult> HandleAsync(
        Guid idCliente, Guid? idUsuario, Guid contratoId,
        string? motivo,
        DateTime? dataReferencia = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(motivo))
            return new ConfirmarEstagioResult.Invalido(
                ["Motivo da reversão é obrigatório."]);

        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ConfirmarEstagioResult.ModuloInativo();

        var dados = await _repo.ObterDadosReguaAsync(
            idCliente, contratoId, ct);
        if (dados is null)
            return new ConfirmarEstagioResult.NaoEncontrado();
        if (dados.EstagioConfirmado is null)
            return new ConfirmarEstagioResult.Invalido(
                ["Não há confirmação ativa para reverter."]);
        if (dados.EstagioConfirmado >= 5
            || dados.StatusContrato == "cancelado")
        {
            return new ConfirmarEstagioResult.Invalido(
                ["Cancelamento confirmado não reverte: contrato " +
                 "cancelado não reativa; cliente que volta ganha " +
                 "licença e contrato novos."]);
        }

        var referencia = dataReferencia?.Date
            ?? ReguaInadimplencia.DataReferencia(DateTimeOffset.UtcNow);
        var calculado = ReguaMontagem.Calcular(dados, referencia);

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            var encerrado = await _repo.EncerrarConfirmacaoAtivaAsync(
                _uow.Connection, _uow.Transaction, contratoId,
                motivo.Trim(), ct);
            if (encerrado is null)
            {
                await _uow.RollbackAsync(ct);
                return new ConfirmarEstagioResult.Invalido(
                    ["Não há confirmação ativa para reverter."]);
            }
            var dadosDepois = JsonSerializer.Serialize(new
            {
                EstagioRevertido = encerrado.Value,
                EstagioCalculado = calculado.Estagio,
                Motivo = motivo.Trim(),
            });
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contratoId,
                "confirmacao_revertida",
                $"Confirmação do estágio {encerrado.Value} revertida " +
                $"pelo administrador. Motivo: {motivo.Trim()} " +
                $"Estágio calculado continua {calculado.Estagio} " +
                $"({calculado.StatusFinanceiro}).",
                idUsuario, dadosDepois, ct);
            await _uow.CommitAsync(ct);
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var regua = await new ObterReguaContratoHandler(_repo)
            .HandleAsync(idCliente, contratoId, referencia, ct);
        return regua is ObterReguaResult.Sucesso sucesso
            ? new ConfirmarEstagioResult.Sucesso(sucesso.Regua)
            : new ConfirmarEstagioResult.NaoEncontrado();
    }
}

/// <summary>
/// Montagem compartilhada da régua (calculado + aplicado +
/// encargos) para detalhe, lista de inadimplência e retorno das
/// confirmações — uma conta só, como manda a decisão E1.
/// </summary>
internal static class ReguaMontagem
{
    public static PrazosRegua Prazos(DadosReguaContratoResult dados) =>
        new(dados.DiasCarencia, dados.DiasAteRestrito,
            dados.DiasAteSuspensao, dados.PrazoXDias,
            dados.DiasAteCancelamento);

    public static ResultadoRegua Calcular(
        DadosReguaContratoResult dados, DateTime referencia) =>
        ReguaInadimplencia.Calcular(
            dados.StatusContrato, dados.TitulosAbertos,
            Prazos(dados), referencia);

    public static ReguaContratoResult Montar(
        Guid contratoId, DadosReguaContratoResult dados,
        DateTime referencia)
    {
        var prazos = Prazos(dados);
        var calculado = Calcular(dados, referencia);
        var aplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, dados.ModoAplicacaoEstagios,
            dados.EstagioConfirmado, dados.AdiarEfeitoFimSemana,
            referencia);

        // Encargos abertos do título que manda (tarefa 2.2,
        // decisão E3), recalculados na data de referência.
        var composicao = new ComposicaoDevido(0, 0, 0, 0);
        var tituloQueManda = dados.TitulosAbertos.FirstOrDefault(
            t => t.Id == calculado.TituloQueMandaId);
        if (tituloQueManda is not null)
            composicao = ComposicaoDe(dados, tituloQueManda, referencia);

        return new ReguaContratoResult(
            contratoId,
            dados.StatusContrato,
            referencia,
            calculado.Estagio,
            calculado.StatusFinanceiro,
            calculado.DiasAtraso,
            calculado.TituloQueMandaId,
            calculado.VencimentoTituloQueManda,
            calculado.SaldoTituloQueMandaCentavos,
            calculado.ProximoMarcoEm,
            calculado.ProximoEstagio,
            dados.DiasCarencia,
            dados.DiasAteRestrito,
            dados.DiasAteSuspensao,
            dados.PrazoXDias,
            dados.DiasAteCancelamento,
            dados.ModoAplicacaoEstagios,
            dados.AdiarEfeitoFimSemana,
            composicao.MultaCentavos,
            composicao.JurosCentavos,
            composicao.TotalDevidoCentavos,
            aplicado.Estagio,
            aplicado.StatusFinanceiro,
            aplicado.AguardandoConfirmacao,
            aplicado.EfeitoAdiadoAte,
            dados.EstagioConfirmado,
            dados.ConfirmadoEm,
            dados.ConfirmacaoMotivo,
            dados.MultaPercentual,
            dados.JurosMensalPercentual,
            dados.DevolucaoProporcionalCentavos,
            EstagioDesde(calculado, prazos));
    }

    public static InadimplenciaItemResult MontarItem(
        DadosReguaContratoResult dados, DateTime referencia)
    {
        var prazos = Prazos(dados);
        var calculado = Calcular(dados, referencia);
        var aplicado = EstagioAplicadoRegua.Calcular(
            calculado, prazos, dados.ModoAplicacaoEstagios,
            dados.EstagioConfirmado, dados.AdiarEfeitoFimSemana,
            referencia);

        // Devido com encargos de todos os títulos abertos
        // vencidos (ambiguidade A4: encargos somam título a
        // título; quem manda no estágio é o mais antigo).
        long saldo = 0, multa = 0, juros = 0;
        foreach (var titulo in dados.TitulosAbertos
                     .Where(t => t.Vencimento.Date < referencia.Date))
        {
            var composicao = ComposicaoDe(dados, titulo, referencia);
            saldo += composicao.SaldoPrincipalCentavos;
            multa += composicao.MultaCentavos;
            juros += composicao.JurosCentavos;
        }

        return new InadimplenciaItemResult(
            dados.ContratoId,
            dados.ClienteNome ?? string.Empty,
            dados.AplicativoTitulo,
            dados.StatusContrato,
            dados.ModoAplicacaoEstagios,
            calculado.Estagio,
            calculado.StatusFinanceiro,
            aplicado.Estagio,
            aplicado.StatusFinanceiro,
            aplicado.AguardandoConfirmacao,
            aplicado.EfeitoAdiadoAte,
            // Contrato cancelado não calcula régua (dias 0 na
            // função pura), mas a dívida continua vencida: a
            // lista mostra o atraso do título mais antigo.
            dados.StatusContrato == "cancelado"
                && dados.TitulosAbertos.Count > 0
                ? Math.Max(
                    (referencia.Date
                        - dados.TitulosAbertos.Min(t => t.Vencimento.Date)).Days,
                    0)
                : calculado.DiasAtraso,
            calculado.VencimentoTituloQueManda,
            EstagioDesde(calculado, prazos),
            saldo, multa, juros, saldo + multa + juros,
            calculado.ProximoMarcoEm,
            calculado.ProximoEstagio,
            ClienteFinalId: dados.ClienteFinalId,
            EmailCobranca: dados.EmailCobranca,
            AvisosOptOut: dados.AvisosOptOut);
    }

    internal static ComposicaoDevido ComposicaoDe(
        DadosReguaContratoResult dados, TituloAbertoRegua titulo,
        DateTime referencia)
    {
        var lancamentos = (dados.Lancamentos ?? [])
            .Where(l => l.TituloId == titulo.Id)
            .Select(l => l.Lancamento)
            .ToList();
        return EncargosAtraso.Calcular(
            titulo.SaldoCentavos
                + lancamentos.Sum(l => l.PrincipalCentavos),
            titulo.Vencimento,
            referencia,
            new ConfiguracaoEncargos(
                dados.MultaPercentual, dados.JurosMensalPercentual),
            lancamentos);
    }

    private static DateTime? EstagioDesde(
        ResultadoRegua calculado, PrazosRegua prazos)
    {
        if (calculado.VencimentoTituloQueManda is not { } vencimento
            || calculado.Estagio == 0)
        {
            return null;
        }
        var limiar = calculado.Estagio switch
        {
            1 => 1,
            2 => 2,
            3 => prazos.DiasCarencia + 1,
            4 => prazos.DiasAteSuspensao,
            _ => prazos.DiasAteCancelamento,
        };
        return vencimento.Date.AddDays(limiar);
    }
}
