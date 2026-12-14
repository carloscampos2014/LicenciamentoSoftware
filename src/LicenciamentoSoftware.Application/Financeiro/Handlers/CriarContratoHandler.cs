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
/// Cadastro de contrato (tarefas 1.1/1.2/1.3). Contrato só nasce
/// sobre licença existente do vendedor ainda não vinculada a
/// nenhum contrato — um contrato por licença, para sempre
/// (decisão D1). Grava contrato, configuração da régua do contrato
/// e eventos de trilha na mesma transação. Conforme a escolha D2
/// do vendedor, o primeiro título (ou todas as parcelas da compra
/// única) nasce automático ao salvar, na mesma transação; se ele
/// optou por gerar manualmente, nenhum título nasce aqui.
/// </summary>
public sealed class CriarContratoHandler
{
    private readonly IContratoRepository _repo;
    private readonly IUnitOfWork _uow;
    private readonly CriarContratoValidator _validator;

    public CriarContratoHandler(IContratoRepository repo, IUnitOfWork uow)
    {
        _repo = repo;
        _uow = uow;
        _validator = new CriarContratoValidator();
    }

    public async Task<CriarContratoResult> HandleAsync(
        CriarContratoCommand command, CancellationToken ct = default)
    {
        var validacao = await _validator.ValidateAsync(command, ct);
        if (!validacao.IsValid)
            return new CriarContratoResult.Invalido(
                validacao.Errors.Select(e => e.ErrorMessage).ToList());

        // Flag desligada: módulo indisponível, sem vazar dado (D7).
        if (!await _repo.ModuloFinanceiroAtivoAsync(command.IdCliente, ct))
            return new CriarContratoResult.ModuloInativo();

        var licenca = await _repo.BuscarLicencaDoVendedorAsync(
            command.IdCliente, command.LicencaId, ct);
        if (licenca is null)
            return new CriarContratoResult.LicencaNaoEncontrada();
        if (!licenca.Ativo)
            return new CriarContratoResult.Invalido(
                ["Licença inativa não aceita contrato novo."]);

        if (await _repo.LicencaJaTemContratoAsync(command.LicencaId, ct))
            return new CriarContratoResult.LicencaJaVinculada();

        Contrato contrato;
        try
        {
            contrato = Contrato.Criar(
                command.IdCliente,
                licenca.ClienteFinalId,
                licenca.ClienteFinalRazaoSocial,
                licenca.ClienteFinalDocumento,
                licenca.ClienteFinalEmail,
                command.LicencaId,
                command.Tipo,
                command.Periodicidade,
                command.TipoContagem,
                command.QuantidadeContratada,
                command.PrecoUnitarioCentavos,
                command.DescontoPercentual,
                command.DataInicio,
                command.DiaVencimento,
                command.PeriodoTesteDias,
                command.NumeroParcelas,
                command.GerarPrimeiroTituloAutomatico,
                command.PoliticaPosQuitacao,
                command.RegraAmpliacao,
                command.RegraTransferencia,
                command.PoliticaDevolucao,
                command.ReferenciaFiscal,
                command.AntecedenciaGeracaoDias ?? 10);
        }
        catch (DomainException ex)
        {
            return new CriarContratoResult.Invalido([ex.Message]);
        }

        // Régua do contrato: escolha do vendedor ou sugestão global
        // semeada (decisão 0.1). Compra única não tem periodicidade
        // para herdar padrão: usa a sugestão mensal se o vendedor
        // não informar prazos próprios. Cancelamento e encargos
        // (E5/E3, tarefa 2.6) seguem a mesma regra: o que o
        // vendedor não escolheu nasce com a sugestão semeada
        // (90 dias, multa 2%, juros 1% ao mês).
        var padrao = await _repo.BuscarReguaGlobalAsync(
            command.Periodicidade ?? "mensal", ct);
        var regua = command.Regua;
        if (regua is null)
        {
            if (padrao is null)
                return new CriarContratoResult.Invalido(
                    ["Informe os prazos da régua do contrato."]);
            regua = new ReguaEscolha(
                padrao.DiasCarencia, padrao.DiasAteRestrito,
                padrao.DiasAteSuspensao, padrao.PrazoXDias);
        }
        var diasAteCancelamento = regua.DiasAteCancelamento
            ?? padrao?.DiasAteCancelamento ?? 90;
        var multaPercentual = regua.MultaPercentual
            ?? padrao?.MultaPercentual ?? 2;
        var jurosMensalPercentual = regua.JurosMensalPercentual
            ?? padrao?.JurosMensalPercentual ?? 1;

        // Aplicação dos estágios duros (E2, tarefa 2.6): contrato
        // novo nasce com a sugestão manual pré-selecionada quando
        // o vendedor não escolhe; contratos existentes mantêm o
        // automático que já estava no ar. Adiamento de fim de
        // semana (E7): sugestão desligada.
        var modoAplicacaoEstagios =
            command.ModoAplicacaoEstagios ?? "manual";
        var adiarEfeitoFimSemana =
            command.AdiarEfeitoFimSemana ?? false;

        await _uow.BeginAsync(cancellationToken: ct);
        try
        {
            await _repo.InserirContratoAsync(
                _uow.Connection, _uow.Transaction, contrato,
                modoAplicacaoEstagios, adiarEfeitoFimSemana, ct);
            await _repo.InserirConfiguracaoReguaAsync(
                _uow.Connection, _uow.Transaction,
                contrato.Id, command.IdCliente, command.Periodicidade,
                regua.DiasCarencia, regua.DiasAteRestrito,
                regua.DiasAteSuspensao, regua.PrazoXDias,
                diasAteCancelamento, multaPercentual,
                jurosMensalPercentual, ct);

            var dadosDepois = JsonSerializer.Serialize(new
            {
                contrato.LicencaId,
                contrato.Tipo,
                contrato.Periodicidade,
                contrato.TipoContagem,
                contrato.QuantidadeContratada,
                contrato.PrecoUnitarioCentavos,
                contrato.DescontoPercentual,
                contrato.ValorPeriodoCentavos,
                contrato.PeriodoTesteDias,
                contrato.GerarPrimeiroTituloAutomatico,
                contrato.PoliticaPosQuitacao,
                contrato.RegraAmpliacao,
                contrato.RegraTransferencia,
                contrato.PoliticaDevolucao,
                ModoAplicacaoEstagios = modoAplicacaoEstagios,
                AdiarEfeitoFimSemana = adiarEfeitoFimSemana,
                contrato.AntecedenciaGeracaoDias,
                DiasAteCancelamento = diasAteCancelamento,
                MultaPercentual = multaPercentual,
                JurosMensalPercentual = jurosMensalPercentual,
            });

            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                "criacao",
                $"Contrato criado para {contrato.ClienteNome} " +
                $"({CalculoFinanceiro.CicloPorExtenso(contrato.Tipo, contrato.Periodicidade)}).",
                command.IdUsuario, dadosDepois, ct);
            await _repo.InserirEventoTrilhaAsync(
                _uow.Connection, _uow.Transaction, contrato.Id,
                "vinculo_licenca",
                $"Licença vinculada ao contrato ({licenca.AplicativoTitulo}).",
                command.IdUsuario, dadosDepois, ct);

            // D2: primeiro título automático ao salvar (sugestão
            // pré-selecionada), vencimento na data de início; compra
            // única parcelada gera todas as parcelas de uma vez.
            // Escolha manual do vendedor: nenhum título nasce aqui.
            if (contrato.GerarPrimeiroTituloAutomatico)
            {
                var (titulos, erro) = GeracaoTitulos.MontarProximos(
                    ContratoParaTitulo.De(contrato), [], vencimentoEscolhido: null);
                if (erro is not null)
                    throw new DomainException(erro);
                await GeracaoTitulos.InserirComTrilhaAsync(
                    _repo, _uow, titulos, command.IdUsuario, "manual", ct);
            }

            // Vigência inicial derivada (spec 4.1/4.3, T1.4.4): sem
            // baixa, a licença vale pelo teste declarado (início +
            // dias de teste; zero = sem dias extras). A partir do
            // vínculo, quem move a vigência é o financeiro, sempre
            // recalculando dos títulos quitados (tarefa 1.4).
            await RecalculoVigencia.RecalcularAsync(
                _repo, _uow, contrato.Id, contrato.LicencaId,
                contrato.Tipo, contrato.DataInicio,
                contrato.PeriodoTesteDias, contrato.PoliticaPosQuitacao,
                contrato.Status, licenca.VigenciaFim,
                command.IdUsuario, ct);

            await _uow.CommitAsync(ct);
        }
        catch (LicencaJaVinculadaException)
        {
            await _uow.RollbackAsync(ct);
            return new CriarContratoResult.LicencaJaVinculada();
        }
        catch
        {
            await _uow.RollbackAsync(ct);
            throw;
        }

        var detalhe = await _repo.BuscarPorIdAsync(command.IdCliente, contrato.Id, ct);
        return new CriarContratoResult.Sucesso(detalhe!);
    }
}

public abstract record CriarContratoResult
{
    private CriarContratoResult() { }
    public sealed record Sucesso(ContratoDetalheResult Contrato) : CriarContratoResult;
    public sealed record Invalido(IReadOnlyList<string> Erros) : CriarContratoResult;
    public sealed record ModuloInativo : CriarContratoResult;
    public sealed record LicencaNaoEncontrada : CriarContratoResult;
    public sealed record LicencaJaVinculada : CriarContratoResult;
}
