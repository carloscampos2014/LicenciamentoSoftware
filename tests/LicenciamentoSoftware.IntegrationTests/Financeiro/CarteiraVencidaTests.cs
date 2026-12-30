using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Carteira vencida com PostgreSQL real (Fase 5,
/// tarefa 5.2, issue #304; decisão H4). Referência
/// determinística: 16/12/2026. As faixas de atraso
/// (1 a 15, 16 a 30, 31 a 60, mais de 60 dias) somam o
/// saldo que falta, não o valor de face: título de
/// R$ 270 vencido há 20 dias com baixa parcial de
/// R$ 100 entra na faixa 16 a 30 com R$ 170 (exemplo
/// fechado da H4; o do brief, R$ 300 menos R$ 100,
/// entra com R$ 200). O total das faixas é o total
/// vencido do Resumo da Fase 1, da mesma fonte, e cada
/// faixa e cada estágio da régua listam os contratos.
/// </summary>
[Trait("Category", "Integration")]
public class CarteiraVencidaTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTime Referencia =
        new(2026, 12, 16);
    private static readonly int[] DiasBorda =
        [1, 15, 16, 30, 31, 60, 61];

    // Régua do teste: carência 5, restrito depois da
    // carência, suspensão aos 30, cancelamento aos 90,
    // encargos zerados para o exemplo da H4 fechar no
    // saldo exato (zero desliga o encargo, decisão E3).
    private static readonly ReguaEscolha ReguaSemEncargos = new(
        DiasCarencia: 5,
        DiasAteRestrito: 6,
        DiasAteSuspensao: 30,
        PrazoXDias: 30,
        DiasAteCancelamento: 90,
        MultaPercentual: 0,
        JurosMensalPercentual: 0);

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public CarteiraVencidaTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_carteira_{Guid.NewGuid():N}";
        _connectionString = ReplaceDatabase(baseConn, _testDatabase);
        new DatabaseMigrator(_connectionString).MigrateUp();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        GC.SuppressFinalize(this);

        try
        {
            var adminConn = ReplaceDatabase(_connectionString, "postgres");
            using var conn = new NpgsqlConnection(adminConn);
            conn.Open();
            conn.Execute(
                $"DROP DATABASE IF EXISTS \"{_testDatabase}\" WITH (FORCE)");
        }
        catch
        {
            // Ignora falha no cleanup
        }
    }

    // T5.2.1 (exemplo H4) — R$ 270 vencido há 20 dias
    // com baixa parcial de R$ 100 entra na faixa 16 a 30
    // com R$ 170; R$ 300 com a mesma parcial entra com
    // R$ 200. Soma das faixas igual ao total vencido da
    // mesma fonte do Resumo, e a faixa lista os
    // contratos com saldo, dias e estágio.
    [Fact]
    public async Task T521_ExemploH4_SaldoParcialNaFaixa16a30ETotalFecha()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);

        // Primeiro título vence no início do contrato:
        // 26/11/2026, 20 dias antes da referência.
        var contrato270 = await CriarContratoAsync(
            conn, vendedor, "Cliente Duzentos e Setenta",
            precoUnitarioCentavos: 27_000,
            dataInicio: new DateTime(2026, 11, 26),
            gerarPrimeiroTitulo: true);
        await BaixarParcialAsync(
            vendedor.Cliente,
            TituloDoContrato(conn, contrato270),
            valorCentavos: 10_000);

        var contrato300 = await CriarContratoAsync(
            conn, vendedor, "Cliente Trezentos",
            precoUnitarioCentavos: 30_000,
            dataInicio: new DateTime(2026, 11, 26),
            gerarPrimeiroTitulo: true);
        await BaixarParcialAsync(
            vendedor.Cliente,
            TituloDoContrato(conn, contrato300),
            valorCentavos: 10_000);

        var carteira = await CarteiraAsync(vendedor.Cliente);

        carteira.DataReferencia.Should().Be(Referencia);
        carteira.TotalSaldoCentavos.Should().Be(37_000);
        carteira.MultaCentavos.Should().Be(0);
        carteira.JurosCentavos.Should().Be(0);
        carteira.TotalDevidoCentavos.Should().Be(37_000);
        carteira.QuantidadeTitulos.Should().Be(2);
        carteira.QuantidadeContratos.Should().Be(2);
        carteira.Faixas.Should().HaveCount(4);
        carteira.Faixas.Sum(f => f.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);
        carteira.Estagios.Sum(e => e.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);

        // Mesma fonte do total vencido do Resumo da
        // Fase 1 (título aberto vencido, saldo de
        // principal maior que zero), conferida direto no
        // banco com a referência determinística — o
        // Resumo em si usa o CURRENT_DATE do banco.
        var totalVencidoFonte = conn.QuerySingle<long>(
            @"WITH vencidos AS (
                  SELECT (t.valor_centavos - COALESCE((
                      SELECT SUM(COALESCE(
                          CASE WHEN b.tipo = 'estorno'
                               THEN -b.valor_principal_centavos
                               ELSE b.valor_principal_centavos END,
                          b.valor_centavos))
                      FROM baixa b
                      WHERE b.titulo_id = t.id), 0)) AS saldo
                  FROM titulo t
                  JOIN contrato c ON c.id = t.contrato_id
                  WHERE c.id_cliente = @IdCliente
                    AND t.status = 'aberto'
                    AND t.vencimento < DATE '2026-12-16'
              )
              SELECT COALESCE(SUM(saldo), 0)::bigint
              FROM vencidos WHERE saldo > 0",
            new { IdCliente = vendedor.Cliente });
        totalVencidoFonte.Should().Be(37_000);
        carteira.TotalSaldoCentavos
            .Should().Be(totalVencidoFonte);

        var faixa = Faixa(carteira, "16_30");
        faixa.TotalSaldoCentavos.Should().Be(37_000);
        faixa.QuantidadeTitulos.Should().Be(2);
        faixa.Contratos.Should().HaveCount(2);

        var do270 = Contrato(faixa.Contratos, contrato270);
        do270.ClienteNome.Should()
            .Be("Cliente Duzentos e Setenta");
        do270.SaldoCentavos.Should().Be(17_000);
        do270.DiasAtraso.Should().Be(20);
        do270.Cancelado.Should().BeFalse();
        // 20 dias: passou da carência (5), antes da
        // suspensão (30) — estágio 3 calculado; sem o job
        // da 5.4 ter rodado, o aplicado ainda é o teto 2,
        // sem aguardar clique (H2).
        do270.EstagioCalculado.Should().Be((int?)3);
        do270.StatusFinanceiroCalculado.Should().Be("restrita");
        do270.EstagioAplicado.Should().Be((int?)2);
        do270.AguardandoConfirmacao.Should().BeFalse();

        var do300 = Contrato(faixa.Contratos, contrato300);
        do300.SaldoCentavos.Should().Be(20_000);
        do300.DiasAtraso.Should().Be(20);

        // As outras faixas existem, zeradas.
        Faixa(carteira, "1_15").TotalSaldoCentavos.Should().Be(0);
        Faixa(carteira, "31_60").TotalSaldoCentavos.Should().Be(0);
        Faixa(carteira, "mais_60").TotalSaldoCentavos.Should().Be(0);

        // Quebra por estágio calculado: os dois estão no
        // estágio 3, com a lista dos contratos.
        var estagio3 = Estagio(carteira, 3);
        estagio3.TotalSaldoCentavos.Should().Be(37_000);
        estagio3.Contratos.Should().HaveCount(2);
    }

    // T5.2.1 (bordas das faixas) — 1 e 15 dias na
    // primeira faixa, 16 e 30 na segunda, 31 e 60 na
    // terceira, 61 na última. Título que vence hoje
    // (dia 0) não está vencido; a vencer, baixado e
    // cancelado também ficam fora. Contrato com título
    // em cada faixa aparece em cada uma com o saldo
    // daquela faixa.
    [Fact]
    public async Task T521_BordasDasFaixasEVenceHojeFora()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var contrato = await CriarContratoAsync(
            conn, vendedor, "Cliente Bordas",
            precoUnitarioCentavos: 10_000,
            dataInicio: new DateTime(2026, 9, 1),
            gerarPrimeiroTitulo: false);

        var numero = 1;
        foreach (var dias in DiasBorda)
        {
            SemearTitulo(conn, contrato, numero++,
                tipo: "periodo", valorCentavos: 10_000,
                vencimento: Referencia.AddDays(-dias),
                status: "aberto");
        }
        // Vence hoje: dia 0, ainda não vencido.
        SemearTitulo(conn, contrato, numero++,
            tipo: "periodo", valorCentavos: 99_900,
            vencimento: Referencia, status: "aberto");
        // A vencer amanhã, baixado e cancelado vencidos:
        // nenhum entra na carteira.
        SemearTitulo(conn, contrato, numero++,
            tipo: "periodo", valorCentavos: 88_800,
            vencimento: Referencia.AddDays(1),
            status: "aberto");
        SemearTitulo(conn, contrato, numero++,
            tipo: "periodo", valorCentavos: 77_700,
            vencimento: Referencia.AddDays(-40),
            status: "baixado");
        SemearTitulo(conn, contrato, numero,
            tipo: "periodo", valorCentavos: 66_600,
            vencimento: Referencia.AddDays(-40),
            status: "cancelado");

        var carteira = await CarteiraAsync(vendedor.Cliente);

        carteira.TotalSaldoCentavos.Should().Be(70_000);
        carteira.QuantidadeTitulos.Should().Be(7);
        carteira.QuantidadeContratos.Should().Be(1);

        var faixa1 = Faixa(carteira, "1_15");
        faixa1.TotalSaldoCentavos.Should().Be(20_000);
        faixa1.QuantidadeTitulos.Should().Be(2);
        var naFaixa1 = Contrato(faixa1.Contratos, contrato);
        naFaixa1.SaldoCentavos.Should().Be(20_000);
        naFaixa1.DiasAtraso.Should().Be(15);
        naFaixa1.QuantidadeTitulos.Should().Be(2);

        var faixa2 = Faixa(carteira, "16_30");
        faixa2.TotalSaldoCentavos.Should().Be(20_000);
        Contrato(faixa2.Contratos, contrato)
            .DiasAtraso.Should().Be(30);

        var faixa3 = Faixa(carteira, "31_60");
        faixa3.TotalSaldoCentavos.Should().Be(20_000);
        Contrato(faixa3.Contratos, contrato)
            .DiasAtraso.Should().Be(60);

        var faixa4 = Faixa(carteira, "mais_60");
        faixa4.TotalSaldoCentavos.Should().Be(10_000);
        faixa4.DiasMaximo.Should().BeNull();
        var naFaixa4 = Contrato(faixa4.Contratos, contrato);
        naFaixa4.SaldoCentavos.Should().Be(10_000);
        naFaixa4.DiasAtraso.Should().Be(61);

        // No estágio o contrato entra uma vez, com o
        // saldo vencido inteiro: o título que manda é o
        // de 61 dias — estágio 4 (suspensão aos 30,
        // cancelamento aos 90).
        var estagio4 = Estagio(carteira, 4);
        estagio4.TotalSaldoCentavos.Should().Be(70_000);
        var noEstagio = Contrato(estagio4.Contratos, contrato);
        noEstagio.SaldoCentavos.Should().Be(70_000);
        noEstagio.DiasAtraso.Should().Be(61);
        noEstagio.QuantidadeTitulos.Should().Be(7);
        noEstagio.VencimentoMaisAntigo
            .Should().Be(Referencia.AddDays(-61));
    }

    // T5.2.1 (quebra por estágio, cancelado marcado,
    // renegociado fora, sem régua sem sumir) — estágios
    // 1 a 5 com os contratos de cada um; contrato
    // cancelado com saldo continua na carteira marcado
    // como cancelado; título renegociado sai pelo acordo
    // novo; contrato sem régua gravada cai no grupo
    // "sem régua", sem estágio inventado e sem sumir do
    // total.
    [Fact]
    public async Task T521_EstagiosCanceladoRenegociadoESemRegua()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);

        // Estágio 1: 1 dia de atraso.
        var estagio1 = await ContratoComTituloAsync(
            conn, vendedor, "Cliente Estagio Um",
            valorCentavos: 10_000, diasAtraso: 1);
        // Estágio 2: 3 dias, dentro da carência de 5.
        var estagio2 = await ContratoComTituloAsync(
            conn, vendedor, "Cliente Estagio Dois",
            valorCentavos: 20_000, diasAtraso: 3);
        // Estágio 3: 20 dias, calculado sem aplicação
        // gravada ainda.
        var estagio3 = await ContratoComTituloAsync(
            conn, vendedor, "Cliente Estagio Tres",
            valorCentavos: 30_000, diasAtraso: 20);
        // Estágio 4: 40 dias, aplicação automática gravada
        // pelo job da 5.4.
        var estagio4 = await ContratoComTituloAsync(
            conn, vendedor, "Cliente Estagio Quatro",
            valorCentavos: 40_000, diasAtraso: 40,
            modoAplicacaoEstagios: "automatico");
        // Cancelado com saldo: 100 dias, marcado.
        var cancelado = await ContratoComTituloAsync(
            conn, vendedor, "Cliente Cancelado",
            valorCentavos: 50_000, diasAtraso: 100);
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' " +
            "WHERE id = @Id",
            new { Id = cancelado });
        // Renegociado: o vencido antigo de 50 dias saiu;
        // quem conta é o acordo, vencido há 10 dias.
        var renegociado = await CriarContratoAsync(
            conn, vendedor, "Cliente Renegociado",
            precoUnitarioCentavos: 80_000,
            dataInicio: new DateTime(2026, 9, 1),
            gerarPrimeiroTitulo: false);
        SemearTitulo(conn, renegociado, numero: 1,
            tipo: "periodo", valorCentavos: 80_000,
            vencimento: Referencia.AddDays(-50),
            status: "renegociado");
        SemearTitulo(conn, renegociado, numero: 2,
            tipo: "renegociacao", valorCentavos: 80_000,
            vencimento: Referencia.AddDays(-10),
            status: "aberto");
        // Sem régua gravada (contrato antigo): entra no
        // total, sem estágio inventado.
        var semRegua = await ContratoComTituloAsync(
            conn, vendedor, "Cliente Sem Regua",
            valorCentavos: 60_000, diasAtraso: 5);
        conn.Execute(
            "DELETE FROM configuracao_regua " +
            "WHERE contrato_id = @Id",
            new { Id = semRegua });
        // Aplicação automática do estágio 4 já gravada
        // pelo job da 5.4 (origem automática, H2).
        conn.Execute(
            @"INSERT INTO confirmacao_estagio
                  (contrato_id, estagio, motivo, origem)
              VALUES (@Id, 4, 'Aplicação automática (teste)',
                      'automatica')",
            new { Id = estagio4 });

        var carteira = await CarteiraAsync(vendedor.Cliente);

        carteira.TotalSaldoCentavos.Should().Be(290_000);
        carteira.QuantidadeContratos.Should().Be(7);
        carteira.Faixas.Sum(f => f.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);
        carteira.Estagios.Sum(e => e.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);

        // Faixas: 1 a 15 concentra estágio 1, 2, o acordo
        // renegociado e o sem régua.
        Faixa(carteira, "1_15").TotalSaldoCentavos
            .Should().Be(170_000);
        Faixa(carteira, "16_30").TotalSaldoCentavos
            .Should().Be(30_000);
        Faixa(carteira, "31_60").TotalSaldoCentavos
            .Should().Be(40_000);
        var mais60 = Faixa(carteira, "mais_60");
        mais60.TotalSaldoCentavos.Should().Be(50_000);
        var canceladoNaFaixa =
            Contrato(mais60.Contratos, cancelado);
        canceladoNaFaixa.Cancelado.Should().BeTrue();
        canceladoNaFaixa.StatusContrato.Should().Be("cancelado");
        canceladoNaFaixa.SaldoCentavos.Should().Be(50_000);
        canceladoNaFaixa.DiasAtraso.Should().Be(100);
        canceladoNaFaixa.EstagioCalculado.Should().Be((int?)5);

        // O renegociado aparece pelo acordo: 10 dias,
        // não 50, e uma vez só.
        var acordo = Contrato(
            Faixa(carteira, "1_15").Contratos, renegociado);
        acordo.SaldoCentavos.Should().Be(80_000);
        acordo.DiasAtraso.Should().Be(10);
        acordo.QuantidadeTitulos.Should().Be(1);

        // Quebra por estágio calculado, cada um listando
        // os seus contratos.
        Estagio(carteira, 1).TotalSaldoCentavos.Should().Be(10_000);
        Contrato(Estagio(carteira, 1).Contratos, estagio1)
            .DiasAtraso.Should().Be(1);
        Estagio(carteira, 2).TotalSaldoCentavos.Should().Be(20_000);
        Contrato(Estagio(carteira, 2).Contratos, estagio2)
            .StatusFinanceiroCalculado.Should().Be("tolerancia");
        var grupo3 = Estagio(carteira, 3);
        grupo3.TotalSaldoCentavos.Should().Be(110_000);
        grupo3.Contratos.Should().HaveCount(2);
        Contrato(grupo3.Contratos, estagio3)
            .AguardandoConfirmacao.Should().BeFalse();
        var grupo4 = Estagio(carteira, 4);
        grupo4.TotalSaldoCentavos.Should().Be(40_000);
        var aplicado4 = Contrato(grupo4.Contratos, estagio4);
        aplicado4.EstagioAplicado.Should().Be((int?)4);
        aplicado4.AguardandoConfirmacao.Should().BeFalse();
        Estagio(carteira, 5).TotalSaldoCentavos.Should().Be(50_000);
        Contrato(Estagio(carteira, 5).Contratos, cancelado)
            .Cancelado.Should().BeTrue();

        // Sem régua: grupo próprio no fim, estágio nulo.
        carteira.Estagios.Should().HaveCount(6);
        var grupoSemRegua = carteira.Estagios[^1];
        grupoSemRegua.Estagio.Should().BeNull();
        grupoSemRegua.Codigo.Should().Be("sem_regua");
        grupoSemRegua.TotalSaldoCentavos.Should().Be(60_000);
        var semReguaNaLista =
            Contrato(grupoSemRegua.Contratos, semRegua);
        semReguaNaLista.EstagioCalculado.Should().BeNull();
        semReguaNaLista.DiasAtraso.Should().Be(5);
    }

    // T5.2.1 (encargos separados; isolamento) —
    // com multa de 2% e juros de 1% ao mês, o título de
    // R$ 270 vencido há 20 dias mostra saldo de
    // principal de R$ 270, multa de R$ 5,40 e juros de
    // R$ 1,80 separados, total devido de R$ 277,20 — a
    // mesma conta do Resumo (exemplo da decisão E3).
    // Carteira de um vendedor não vê a do outro; conta
    // com a flag desligada vê a própria normalmente.
    [Fact]
    public async Task T521_EncargosSeparadosIsolamentoEFlagDesligadaNaoBloqueia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);
        var reguaComEncargos = new ReguaEscolha(
            DiasCarencia: 5,
            DiasAteRestrito: 6,
            DiasAteSuspensao: 30,
            PrazoXDias: 30,
            DiasAteCancelamento: 90,
            MultaPercentual: 2,
            JurosMensalPercentual: 1);
        await CriarContratoAsync(
            conn, vendedor, "Cliente Com Encargos",
            precoUnitarioCentavos: 27_000,
            dataInicio: new DateTime(2026, 11, 26),
            gerarPrimeiroTitulo: true,
            regua: reguaComEncargos);

        var outro = SemearVendedor(conn);
        await CriarContratoAsync(
            conn, outro, "Cliente De Outro Vendedor",
            precoUnitarioCentavos: 99_000,
            dataInicio: new DateTime(2026, 11, 26),
            gerarPrimeiroTitulo: true);

        var carteira = await CarteiraAsync(vendedor.Cliente);
        carteira.TotalSaldoCentavos.Should().Be(27_000);
        carteira.MultaCentavos.Should().Be(540);
        carteira.JurosCentavos.Should().Be(180);
        carteira.TotalDevidoCentavos.Should().Be(27_720);
        var faixa = Faixa(carteira, "16_30");
        faixa.TotalSaldoCentavos.Should().Be(27_000);
        faixa.MultaCentavos.Should().Be(540);
        faixa.JurosCentavos.Should().Be(180);
        faixa.TotalDevidoCentavos.Should().Be(27_720);
        faixa.Contratos.Should().ContainSingle()
            .Which.ClienteNome.Should()
            .Be("Cliente Com Encargos");

        var carteiraOutro = await CarteiraAsync(outro.Cliente);
        carteiraOutro.TotalSaldoCentavos.Should().Be(99_000);
        carteiraOutro.QuantidadeContratos.Should().Be(1);

        // Sem controle de flag: carteira continua visível
        // com modulo_financeiro_ativo=false.
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = false " +
            "WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var resultado = await Handler().HandleAsync(
            vendedor.Cliente, Referencia);
        resultado.Should().BeOfType<
                ObterCarteiraVencidaResult.Sucesso>()
            .Which.Carteira.TotalSaldoCentavos.Should().Be(27_000);
    }

    private ObterCarteiraVencidaHandler Handler()
        => new(new ContratoRepository(Factory()));

    private async Task<CarteiraVencidaResult> CarteiraAsync(
        Guid idCliente)
    {
        var resultado = await Handler().HandleAsync(
            idCliente, Referencia);
        return resultado.Should()
            .BeOfType<ObterCarteiraVencidaResult.Sucesso>()
            .Subject.Carteira;
    }

    private static FaixaCarteiraVencidaResult Faixa(
        CarteiraVencidaResult carteira, string codigo)
        => carteira.Faixas.Single(f => f.Codigo == codigo);

    private static EstagioCarteiraVencidaResult Estagio(
        CarteiraVencidaResult carteira, int estagio)
        => carteira.Estagios.Single(e => e.Estagio == estagio);

    private static ContratoCarteiraVencidaResult Contrato(
        IReadOnlyList<ContratoCarteiraVencidaResult> contratos,
        Guid contratoId)
        => contratos.Single(c => c.ContratoId == contratoId);

    private async Task<Guid> ContratoComTituloAsync(
        NpgsqlConnection conn,
        VendedorSemeado vendedor,
        string nomeCliente,
        long valorCentavos,
        int diasAtraso,
        string? modoAplicacaoEstagios = null)
    {
        var contrato = await CriarContratoAsync(
            conn, vendedor, nomeCliente,
            precoUnitarioCentavos: valorCentavos,
            dataInicio: new DateTime(2026, 9, 1),
            gerarPrimeiroTitulo: false,
            modoAplicacaoEstagios: modoAplicacaoEstagios);
        SemearTitulo(conn, contrato, numero: 1,
            tipo: "periodo", valorCentavos: valorCentavos,
            vencimento: Referencia.AddDays(-diasAtraso),
            status: "aberto");
        return contrato;
    }

    private async Task<Guid> CriarContratoAsync(
        NpgsqlConnection conn,
        VendedorSemeado vendedor,
        string nomeCliente,
        long precoUnitarioCentavos,
        DateTime dataInicio,
        bool gerarPrimeiroTitulo,
        ReguaEscolha? regua = null,
        string? modoAplicacaoEstagios = null)
    {
        var factory = Factory();
        var licencaId = SemearLicenca(conn, vendedor, nomeCliente);
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new CriarContratoCommand(
                IdCliente: vendedor.Cliente,
                IdUsuario: null,
                LicencaId: licencaId,
                Tipo: "assinatura",
                Periodicidade: "mensal",
                DataInicio: dataInicio,
                DiaVencimento: dataInicio.Day,
                PeriodoTesteDias: 0,
                TipoContagem: "usuario",
                QuantidadeContratada: 1,
                PrecoUnitarioCentavos: precoUnitarioCentavos,
                DescontoPercentual: 0,
                NumeroParcelas: null,
                ReferenciaFiscal: null,
                GerarPrimeiroTituloAutomatico: gerarPrimeiroTitulo,
                PoliticaPosQuitacao: "fim_vigencia_anterior",
                RegraAmpliacao: "proximo_titulo",
                RegraTransferencia: "transferencia_gratuita",
                PoliticaDevolucao: "proporcional",
                Regua: regua ?? ReguaSemEncargos,
                ModoAplicacaoEstagios: modoAplicacaoEstagios));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato.Id;
    }

    // Baixa parcial pelo caminho de produção, na data
    // de referência: a decomposição gravada é a que
    // abate o saldo da carteira.
    private async Task BaixarParcialAsync(
        Guid idCliente, Guid tituloId, long valorCentavos)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new RegistrarBaixaCommand(
                idCliente, null, tituloId, Referencia,
                valorCentavos, "pix_manual", null));
        var sucesso = resultado.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>()
            .Subject.Resultado;
        sucesso.QuitouTitulo.Should().BeFalse();
    }

    private static Guid TituloDoContrato(
        NpgsqlConnection conn, Guid contratoId)
        => conn.QuerySingle<Guid>(
            "SELECT id FROM titulo WHERE contrato_id = @Id " +
            "ORDER BY numero LIMIT 1",
            new { Id = contratoId });

    // Título real gravado direto, para montar os
    // status e vencimentos que a carteira precisa
    // distinguir (renegociado não nasce de um clique
    // só). A carteira lê a tabela titulo de verdade.
    private static void SemearTitulo(
        NpgsqlConnection conn,
        Guid contratoId,
        int numero,
        string tipo,
        long valorCentavos,
        DateTime vencimento,
        string status)
    {
        conn.Execute(
            @"INSERT INTO titulo
                  (id, contrato_id, numero, tipo,
                   valor_centavos, vencimento, status)
              VALUES
                  (@Id, @ContratoId, @Numero, @Tipo,
                   @ValorCentavos, @Vencimento::date, @Status)",
            new
            {
                Id = Guid.NewGuid(),
                ContratoId = contratoId,
                Numero = numero,
                Tipo = tipo,
                ValorCentavos = valorCentavos,
                Vencimento = vencimento,
                Status = status,
            });
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private DbConnectionFactory Factory() => new(_connectionString);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 2, @Doc, @Email, true)",
            new
            {
                Id = cliente,
                Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 2, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO aplicacao (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPeriodo });

        return new VendedorSemeado(cliente, clienteFinal, aplicacao);
    }

    private static Guid SemearLicenca(
        NpgsqlConnection conn,
        VendedorSemeado vendedor,
        string nomeCliente)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, @Nome, 2, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Nome = nomeCliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });

        var licenca = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO licenca (id, id_cliente, id_cliente_final, id_aplicativo)
              VALUES (@Id, @Cliente, @ClienteFinal, @Aplicacao)",
            new
            {
                Id = licenca, Cliente = vendedor.Cliente,
                ClienteFinal = clienteFinal,
                Aplicacao = vendedor.Aplicacao,
            });
        return licenca;
    }

    private NpgsqlConnection Abrir()
    {
        var conn = new NpgsqlConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private static string ReplaceDatabase(
        string connectionString, string newDatabase)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Database = newDatabase,
        };
        return builder.ConnectionString;
    }
}
