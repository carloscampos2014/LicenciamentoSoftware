using System.Globalization;
using System.Text.Json;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Common;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Queries;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Domain.Entities;
using LicenciamentoSoftware.Domain.Exceptions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Application.Financeiro.Handlers;

/// <summary>
/// Dados do contrato necessários para montar títulos — vem da
/// entidade no cadastro (D2) ou do detalhe na geração manual (D3).
/// </summary>
public sealed record ContratoParaTitulo(
    Guid Id,
    string Tipo,
    string? Periodicidade,
    int QuantidadeContratada,
    long PrecoUnitarioCentavos,
    decimal DescontoPercentual,
    DateTime DataInicio,
    int DiaVencimento,
    int? NumeroParcelas,
    string Status)
{
    public static ContratoParaTitulo De(Contrato contrato) => new(
        contrato.Id, contrato.Tipo, contrato.Periodicidade,
        contrato.QuantidadeContratada, contrato.PrecoUnitarioCentavos,
        contrato.DescontoPercentual, contrato.DataInicio,
        contrato.DiaVencimento, contrato.NumeroParcelas, contrato.Status);

    public static ContratoParaTitulo De(ContratoDetalheResult detalhe) => new(
        detalhe.Id, detalhe.Tipo, detalhe.Periodicidade,
        detalhe.QuantidadeContratada, detalhe.PrecoUnitarioCentavos ?? 0,
        detalhe.DescontoPercentual, detalhe.DataInicio ?? DateTime.MinValue,
        detalhe.DiaVencimento ?? 1, detalhe.NumeroParcelas, detalhe.Status);
}

/// <summary>
/// Regra única de montagem de títulos (tarefa 1.3), usada no
/// cadastro com primeiro título automático (D2) e no botão
/// "gerar próximo título" (D3):
/// - assinatura: um período por vez, sempre o próximo período sem
///   título em sequência a partir da data de início — não pula
///   período nem gera além de um período à frente do último;
/// - compra única sem títulos: a parcela única ou todas as
///   parcelas de uma vez; com títulos, não há próximo título;
/// - contrato cancelado/encerrado não gera título.
/// O vencimento é o escolhido pelo vendedor; sem escolha, vale a
/// sugestão: primeiro título na data de início (D2), seguintes no
/// dia de vencimento do contrato no mês do período.
/// </summary>
public static class GeracaoTitulos
{
    public static (IReadOnlyList<Titulo> Titulos, string? Erro) MontarProximos(
        ContratoParaTitulo contrato,
        IReadOnlyList<TituloResult> existentes,
        DateTime? vencimentoEscolhido)
    {
        if (contrato.Status is "cancelado" or "encerrado")
            return ([], "Contrato cancelado ou encerrado não gera título.");
        if (contrato.DataInicio == DateTime.MinValue)
            return ([], "Contrato sem data de início não gera título.");
        if (vencimentoEscolhido is { } v && v == default)
            return ([], "Vencimento do título é inválido.");

        try
        {
            if (contrato.Tipo == "compra_unica")
            {
                if (existentes.Count > 0)
                    return ([], "Compra única já tem título gerado; não há próximo título.");

                var parcelas = Titulo.GerarParcelasCompraUnica(
                    contrato.Id,
                    vencimentoEscolhido ?? contrato.DataInicio,
                    contrato.DiaVencimento,
                    contrato.NumeroParcelas ?? 1,
                    contrato.QuantidadeContratada,
                    contrato.PrecoUnitarioCentavos,
                    contrato.DescontoPercentual);
                return (parcelas, null);
            }

            var meses = CalculoFinanceiro.MesesPorPeriodicidade(contrato.Periodicidade);
            var dePeriodo = existentes
                .Where(t => t.Tipo == "periodo" && t.PeriodoInicio is not null)
                .ToList();
            // Cobertura de período (tarefa 2.7): título de
            // período e acordo de renegociação cobrem o período
            // de referência deles — na junção, o acordo cobre
            // também o período seguinte, e gerar o próximo não
            // pode duplicar o período juntado. Reagendar/
            // parcelamento cobrem só o período do original, sem
            // empurrar a geração. Número continua a sequência
            // dos títulos de período.
            var coberturas = existentes
                .Where(t => (t.Tipo == "periodo"
                             || (t.Tipo == "renegociacao"
                                 && t.Status != "cancelado"))
                            && t.PeriodoInicio is not null
                            && t.PeriodoFim is not null)
                .ToList();

            DateTime periodoInicio;
            int numero;
            if (coberturas.Count == 0)
            {
                periodoInicio = contrato.DataInicio.Date;
                numero = 1;
            }
            else
            {
                periodoInicio = coberturas
                    .Max(t => t.PeriodoFim!.Value).Date.AddDays(1);
                numero = dePeriodo.Count == 0
                    ? 1
                    : dePeriodo.Max(t => t.Numero) + 1;
            }

            var vencimento = vencimentoEscolhido
                ?? (coberturas.Count == 0
                    ? contrato.DataInicio.Date
                    : CalculoFinanceiro.DataVencimentoNoMes(
                        periodoInicio.Year, periodoInicio.Month,
                        contrato.DiaVencimento));

            var titulo = Titulo.GerarPeriodo(
                contrato.Id, numero, periodoInicio, meses, vencimento,
                contrato.QuantidadeContratada, contrato.PrecoUnitarioCentavos,
                contrato.DescontoPercentual);
            return ([titulo], null);
        }
        catch (DomainException ex)
        {
            return ([], ex.Message);
        }
    }

    /// <summary>
    /// Grava títulos + fatura de cada um (tarefa 3.4) + evento titulo_gerado na transação
    /// da unidade de trabalho (trilha na mesma transação, 4.7).
    /// Origem "manual" (botão/cadastro, ator vendedor) ou
    /// "automática" (job da Fase 3, ator sistema) vai na
    /// descrição e nos dados do evento (spec Fase 3, 4.5).
    /// </summary>
    public static async Task InserirComTrilhaAsync(
        IContratoRepository repo, IUnitOfWork uow,
        IReadOnlyList<Titulo> titulos, Guid? atorUsuarioId,
        string origem, CancellationToken ct)
    {
        foreach (var titulo in titulos)
        {
            await repo.InserirTituloAsync(
                uow.Connection, uow.Transaction, titulo, ct);

            var dadosDepois = JsonSerializer.Serialize(new
            {
                titulo.Numero,
                titulo.Tipo,
                titulo.ValorCentavos,
                Vencimento = titulo.Vencimento.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                PeriodoInicio = titulo.PeriodoInicio?.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                PeriodoFim = titulo.PeriodoFim?.ToString(
                    "yyyy-MM-dd", CultureInfo.InvariantCulture),
                titulo.QuantidadeFotografada,
                titulo.PrecoUnitarioCentavos,
                titulo.MesesFotografados,
                titulo.DescontoPercentual,
                Origem = origem,
            });
            var comoGerado = origem == "automática"
                ? "gerado automaticamente"
                : "gerado";
            var descricao = titulo.Tipo == "parcela_compra_unica"
                ? $"Título {titulo.Numero} (parcela de compra única) {comoGerado}, " +
                  $"vencimento {titulo.Vencimento:dd/MM/yyyy}."
                : $"Título {titulo.Numero} {comoGerado} para o período " +
                  $"{titulo.PeriodoInicio:dd/MM/yyyy} a {titulo.PeriodoFim:dd/MM/yyyy}, " +
                  $"vencimento {titulo.Vencimento:dd/MM/yyyy}.";
            if (origem == "automática")
            {
                await repo.InserirEventoTrilhaTituloAsync(
                    uow.Connection, uow.Transaction, titulo.ContratoId, titulo.Id,
                    "titulo_gerado", descricao, atorUsuarioId, dadosDepois,
                    "sistema", ct);
            }
            else
            {
                await repo.InserirEventoTrilhaTituloAsync(
                    uow.Connection, uow.Transaction, titulo.ContratoId, titulo.Id,
                    "titulo_gerado", descricao, atorUsuarioId, dadosDepois, ct);
            }

            // Fatura nasce junto com o título, na mesma
            // transação (Fase 3, tarefa 3.4, decisão F5) —
            // automático, manual, primeiro título do
            // cadastro, parcelas e pro-rata passam por aqui.
            // Sem interruptor do vendedor (F1) e idempotente
            // por título no repositório.
            await repo.EmitirFaturaAsync(
                uow.Connection, uow.Transaction, titulo.Id,
                atorUsuarioId, origem, ct);
        }
    }

    /// <summary>
    /// Aplica a redução de quantidade pendente (tarefa 1.5,
    /// decisão D6) na transação da geração do próximo título,
    /// manual ou automática (Fase 3, F2: a automática aplica
    /// igual à manual): quantidade vigente e limite técnico da
    /// licença caem para a pendente, com evento "reducao" na
    /// mesma transação e a origem registrada. Sem pendência,
    /// não faz nada. O título em si é montado pelo chamador já
    /// fotografado com a quantidade reduzida.
    /// </summary>
    public static async Task AplicarReducaoPendenteAsync(
        IContratoRepository repo, IUnitOfWork uow,
        ContratoDetalheResult contrato, Guid? atorUsuarioId,
        string origem, CancellationToken ct)
    {
        var pendente = contrato.Tipo == "assinatura"
            ? contrato.QuantidadePendente
            : null;
        if (pendente is null)
            return;

        var meses = CalculoFinanceiro.MesesPorPeriodicidade(
            contrato.Periodicidade);
        var valorPeriodo = CalculoFinanceiro.ValorPeriodoCentavos(
            pendente.Value, contrato.PrecoUnitarioCentavos ?? 0,
            meses, contrato.DescontoPercentual);
        await repo.AtualizarQuantidadeContratoAsync(
            uow.Connection, uow.Transaction, contrato.Id,
            pendente.Value, valorPeriodo, null, ct);
        if (contrato.TipoContagem is "usuario" or "instalacao")
        {
            await repo.AtualizarQuantidadeLicencaAsync(
                uow.Connection, uow.Transaction,
                contrato.LicencaId, contrato.TipoContagem,
                pendente.Value, ct);
        }
        var dadosDepois = JsonSerializer.Serialize(new
        {
            QuantidadeAntes = contrato.QuantidadeContratada,
            QuantidadeDepois = pendente.Value,
            QuantidadePendenteAntes = pendente.Value,
            QuantidadePendenteDepois = (int?)null,
            Efeito = "pendente_aplicada",
            Origem = origem,
        });
        var descricao =
            $"Redução pendente aplicada: quantidade de " +
            $"{contrato.QuantidadeContratada} para {pendente.Value} " +
            "a partir deste título.";
        if (origem == "automática")
        {
            await repo.InserirEventoTrilhaAsync(
                uow.Connection, uow.Transaction, contrato.Id,
                "reducao", descricao, atorUsuarioId, dadosDepois,
                "sistema", ct);
        }
        else
        {
            await repo.InserirEventoTrilhaAsync(
                uow.Connection, uow.Transaction, contrato.Id,
                "reducao", descricao, atorUsuarioId, dadosDepois, ct);
        }
    }
}

/// <summary>
/// Botão "gerar próximo título" (decisão D3): um período por vez,
/// vencimento escolhido pelo vendedor, unicidade por período no
/// banco — clicar duas vezes não duplica.
/// </summary>
public sealed class GerarProximoTituloHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly IFilaConciliacaoRepository? _fila;

    public GerarProximoTituloHandler(
        IContratoRepository repo, IUnitOfWork uow,
        IFilaConciliacaoRepository? fila = null)
    {
        _repo = repo;
        _uow = uow;
        _fila = fila;
    }

    public async Task<GerarProximoTituloResult> HandleAsync(
        GerarProximoTituloCommand command, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(command.IdCliente, ct))
            return new GerarProximoTituloResult.ModuloInativo();

        var contrato = await _repo.BuscarPorIdAsync(
            command.IdCliente, command.ContratoId, ct);
        if (contrato is null)
            return new GerarProximoTituloResult.NaoEncontrado();

        var existentes = await _repo.ListarTitulosDoContratoAsync(
            command.IdCliente, command.ContratoId, ct);

        // Redução pendente (tarefa 1.5, decisão D6): vale do
        // período seguinte — é neste título que ela entra, no
        // uso e na cobrança. O título nasce fotografado com a
        // quantidade reduzida; período pago e título já gerado
        // não são recalculados.
        var pendente = contrato.Tipo == "assinatura"
            ? contrato.QuantidadePendente
            : null;
        var paraTitulo = ContratoParaTitulo.De(contrato);
        if (pendente is not null)
            paraTitulo = paraTitulo with { QuantidadeContratada = pendente.Value };

        var (titulos, erro) = GeracaoTitulos.MontarProximos(
            paraTitulo, existentes, command.Vencimento);
        if (erro is not null)
            return new GerarProximoTituloResult.Invalido([erro]);

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await GeracaoTitulos.AplicarReducaoPendenteAsync(
                _repo, _uow, contrato, command.IdUsuario, "manual", ct);

            await GeracaoTitulos.InserirComTrilhaAsync(
                _repo, _uow, titulos, command.IdUsuario, "manual", ct);

            // Crédito da conciliação manual (tarefa 4.7,
            // ponto A6) abate o título que acabou de
            // nascer, na mesma transação — sem virar
            // conta-corrente do cliente final.
            if (_fila is not null)
            {
                foreach (var titulo in titulos)
                {
                    await CreditoContrato
                        .AplicarPendentesAsync(
                            _repo, _fila, _uow,
                            command.IdCliente, contrato,
                            titulo, command.IdUsuario,
                            "manual", ct);
                }
            }
            await _uow.CommitAsync(ct);
        }
        catch (TituloJaGeradoException)
        {
            await _uow.RollbackAsync(ct);
            return new GerarProximoTituloResult.JaGerado();
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var ids = titulos.Select(t => t.Id).ToHashSet();
        var gravados = (await _repo.ListarTitulosDoContratoAsync(
                command.IdCliente, command.ContratoId, ct))
            .Where(t => ids.Contains(t.Id))
            .ToList();
        return new GerarProximoTituloResult.Sucesso(gravados);
    }
}

public abstract record GerarProximoTituloResult
{
    private GerarProximoTituloResult() { }
    public sealed record Sucesso(IReadOnlyList<TituloResult> Titulos)
        : GerarProximoTituloResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : GerarProximoTituloResult;
    public sealed record NaoEncontrado : GerarProximoTituloResult;
    public sealed record JaGerado : GerarProximoTituloResult;
    public sealed record ModuloInativo : GerarProximoTituloResult;
}

/// <summary>Lista de títulos do vendedor, com situação exibida (1.3).</summary>
public sealed class ListarTitulosHandler
{
    private readonly IContratoRepository _repo;

    public ListarTitulosHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarTitulosResult> HandleAsync(
        ListarTitulosQuery query, CancellationToken ct = default)
    {
        if (query.Situacao is not null
            && query.Situacao is not ("aberto" or "a_vencer" or "vencido"
                or "baixado" or "cancelado" or "renegociado"))
            return new ListarTitulosResult.Invalido(
                ["Situação inválida: use aberto, a_vencer, vencido, baixado, cancelado ou renegociado."]);

        if (query.VencimentoDe is not null
            && query.VencimentoAte is not null
            && query.VencimentoDe.Value.Date > query.VencimentoAte.Value.Date)
            return new ListarTitulosResult.Invalido(
                ["Vencimento inicial maior que o final."]);

        if (!await _repo.ModuloFinanceiroAtivoAsync(query.IdCliente, ct))
            return new ListarTitulosResult.ModuloInativo();

        var pagina = await _repo.ListarTitulosAsync(
            query.IdCliente, query.Situacao, query.ClienteFinal,
            query.ContratoId, query.Pagina, query.TamanhoPagina,
            query.VencimentoDe, query.VencimentoAte, ct);
        return new ListarTitulosResult.Sucesso(pagina);
    }
}

public abstract record ListarTitulosResult
{
    private ListarTitulosResult() { }
    public sealed record Sucesso(PagedResult<TituloResult> Pagina)
        : ListarTitulosResult;
    public sealed record Invalido(IReadOnlyList<string> Erros)
        : ListarTitulosResult;
    public sealed record ModuloInativo : ListarTitulosResult;
}

/// <summary>Títulos de um contrato, para o detalhe do contrato.</summary>
public sealed class ListarTitulosContratoHandler
{
    private readonly IContratoRepository _repo;

    public ListarTitulosContratoHandler(IContratoRepository repo) => _repo = repo;

    public async Task<ListarTitulosContratoResult> HandleAsync(
        Guid idCliente, Guid contratoId, CancellationToken ct = default)
    {
        if (!await _repo.ModuloFinanceiroAtivoAsync(idCliente, ct))
            return new ListarTitulosContratoResult.ModuloInativo();

        var contrato = await _repo.BuscarPorIdAsync(idCliente, contratoId, ct);
        if (contrato is null)
            return new ListarTitulosContratoResult.NaoEncontrado();

        var titulos = await _repo.ListarTitulosDoContratoAsync(
            idCliente, contratoId, ct);
        return new ListarTitulosContratoResult.Sucesso(titulos);
    }
}

public abstract record ListarTitulosContratoResult
{
    private ListarTitulosContratoResult() { }
    public sealed record Sucesso(IReadOnlyList<TituloResult> Titulos)
        : ListarTitulosContratoResult;
    public sealed record NaoEncontrado : ListarTitulosContratoResult;
    public sealed record ModuloInativo : ListarTitulosContratoResult;
}
