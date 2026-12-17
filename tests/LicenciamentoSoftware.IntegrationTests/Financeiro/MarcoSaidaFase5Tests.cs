using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Marco de saída da Fase 5 (tarefa 5.6, issue #308,
/// bateria T5.7.1): ciclo completo de um vendedor em
/// teste com PostgreSQL real — painel conferido contra
/// títulos e contratos (previsto é projeção, faturado
/// bate com os títulos, faixas somam o vencido),
/// estágios 3 e 4 automáticos por um ciclo inteiro sem
/// suspensão indevida na trilha, estágio 5 provado
/// como nunca automático e migração de periodicidade
/// valendo só do período seguinte. Fecha o cronograma
/// das Fases 0 a 5 do módulo financeiro do vendedor.
///
/// Carteira do ciclo (datas passadas e
/// determinísticas, régua mensal carência 5, restrito
/// 8, suspenso 15, cancelamento 90):
/// - inadimplente: mensal 3 x R$ 100,00 com 10% =
///   R$ 270,00, título de 02/01/2025 nunca pago;
///   restrito automático em 10/01, suspenso em 17/01,
///   sugestão de cancelamento em 02/04 (90 dias) sem
///   nenhum job cancelar;
/// - bom pagador mensal de R$ 100,00 desde 10/01/2025,
///   janeiro e fevereiro pagos, março e abril abertos;
/// - anual de R$ 1.200,00 desde 10/02/2025, pago, com
///   o título de fev/2026 já gerado;
/// - anual de R$ 1.200,00 desde 20/05/2024, pago,
///   renovando em 20/05/2025;
/// - mensal de R$ 100,00 desde 10/02/2025 que migra
///   para anual a R$ 1.080,00 a partir de 10/05/2025,
///   com o título de abril intacto a R$ 100,00.
/// Painel conferido em 15/04/2025 contra as somas dos
/// títulos gravados.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class MarcoSaidaFase5Tests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public MarcoSaidaFase5Tests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_saida_fase5_{Guid.NewGuid():N}";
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

    [Fact]
    public async Task T571_CicloCompleto_PainelConferido_EstagiosAutomaticosSemIndevida_CancelamentoNuncaAutomatico()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn);

        // Inadimplente: R$ 270,00 vencidos em 02/01/2025.
        var inadimplente = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 3, precoUnitarioCentavos: 10_000,
            descontoPercentual: 10m,
            dataInicio: new DateTime(2025, 1, 2));
        var tituloInadimplente = (await TitulosAsync(
                vendedor.Cliente, inadimplente.Id))
            .Should().ContainSingle().Subject;
        tituloInadimplente.ValorCentavos.Should().Be(27_000);
        SemearAvisoTolerancia(
            conn, vendedor, inadimplente.Id,
            tituloInadimplente.Id);

        // Bom pagador mensal de R$ 100,00.
        var mensal = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 1, 10));
        await PagarPrimeiroTituloAsync(
            vendedor.Cliente, mensal.Id, 10_000,
            new DateTime(2025, 1, 10));
        var mensalFev = await GerarProximoAsync(
            vendedor.Cliente, mensal.Id,
            new DateTime(2025, 2, 10));
        await BaixarAsync(
            vendedor.Cliente, mensalFev.Id, 10_000,
            new DateTime(2025, 2, 10));
        await GerarProximoAsync(
            vendedor.Cliente, mensal.Id,
            new DateTime(2025, 3, 10));
        await GerarProximoAsync(
            vendedor.Cliente, mensal.Id,
            new DateTime(2025, 4, 10));

        // Anual de R$ 1.200,00 pago, próximo já gerado.
        var anual = await CriarContratoAsync(
            conn, vendedor, periodicidade: "anual",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 2, 10));
        await PagarPrimeiroTituloAsync(
            vendedor.Cliente, anual.Id, 120_000,
            new DateTime(2025, 2, 10));
        var anualSeguinte = await GerarProximoAsync(
            vendedor.Cliente, anual.Id,
            new DateTime(2026, 2, 10));
        anualSeguinte.ValorCentavos.Should().Be(120_000);

        // Anual antigo renovando em 20/05/2025.
        var anualAntigo = await CriarContratoAsync(
            conn, vendedor, periodicidade: "anual",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2024, 5, 20));
        await PagarPrimeiroTituloAsync(
            vendedor.Cliente, anualAntigo.Id, 120_000,
            new DateTime(2024, 5, 20));

        // Mensal que migra para anual a R$ 1.080,00.
        var migrante = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 2, 10));
        await PagarPrimeiroTituloAsync(
            vendedor.Cliente, migrante.Id, 10_000,
            new DateTime(2025, 2, 10));
        var migranteMar = await GerarProximoAsync(
            vendedor.Cliente, migrante.Id,
            new DateTime(2025, 3, 10));
        await BaixarAsync(
            vendedor.Cliente, migranteMar.Id, 10_000,
            new DateTime(2025, 3, 10));
        var migranteAbr = await GerarProximoAsync(
            vendedor.Cliente, migrante.Id,
            new DateTime(2025, 4, 10));
        migranteAbr.ValorCentavos.Should().Be(10_000);

        // Estágios 3 e 4 automáticos por um ciclo
        // inteiro: restrito aos 8 dias, suspenso aos 15,
        // repetir não duplica e aos 90 nada cancela.
        (await RodarJobEstagiosAsync(new DateTime(2025, 1, 10)))
            .Aplicados.Should().Be(1);
        (await ReguaAsync(
                vendedor.Cliente, inadimplente.Id,
                new DateTime(2025, 1, 10)))
            .EstagioAplicado.Should().Be(3);
        (await RodarJobEstagiosAsync(new DateTime(2025, 1, 17)))
            .Aplicados.Should().Be(1);
        (await RodarJobEstagiosAsync(new DateTime(2025, 1, 17)))
            .Aplicados.Should().Be(0);
        var reguaSuspenso = await ReguaAsync(
            vendedor.Cliente, inadimplente.Id,
            new DateTime(2025, 1, 17));
        reguaSuspenso.EstagioAplicado.Should().Be(4);
        reguaSuspenso.StatusFinanceiroAplicado
            .Should().Be("suspensa");
        (await RodarJobEstagiosAsync(new DateTime(2025, 4, 2)))
            .Aplicados.Should().Be(0);
        var regua90 = await ReguaAsync(
            vendedor.Cliente, inadimplente.Id,
            new DateTime(2025, 4, 2));
        regua90.Estagio.Should().Be(5);
        regua90.EstagioAplicado.Should().Be(4);
        regua90.StatusContrato.Should().NotBe("cancelado");

        // Migração registrada em 05/04 e título anual
        // gerado: abril intacto a R$ 100,00.
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var aplicar = new AplicarMigracaoPeriodicidadeHandler(
                new ContratoRepository(factory), uow);
            (await aplicar.HandleAsync(
                    vendedor.Cliente, null, migrante.Id,
                    "anual", 9_000, 0m,
                    new DateTime(2025, 4, 5)))
                .Should().BeOfType<
                    AplicarMigracaoPeriodicidadeResult.Sucesso>()
                .Subject.Resultado
                .ValorPeriodoSeguinteCentavos
                .Should().Be(108_000);
        }
        var migranteAnual = await GerarProximoAsync(
            vendedor.Cliente, migrante.Id,
            new DateTime(2025, 5, 10));
        migranteAnual.ValorCentavos.Should().Be(108_000);
        (await TitulosAsync(vendedor.Cliente, migrante.Id))
            .Single(t => t.Id == migranteAbr.Id)
            .ValorCentavos.Should().Be(10_000);

        var referencia = new DateTime(2025, 4, 15);

        // Receita prevista conferida contra títulos e
        // contratos: faturado é a soma dos títulos do
        // horizonte gravados no banco; previsto é a
        // projeção manual da carteira (suspenso fora).
        var receita = await ReceitaAsync(
            vendedor.Cliente, referencia);
        Mes(receita, 2025, 4).PrevistoCentavos.Should().Be(20_000);
        Mes(receita, 2025, 4).FaturadoCentavos.Should().Be(20_000);
        Mes(receita, 2025, 5).PrevistoCentavos.Should().Be(238_000);
        Mes(receita, 2025, 5).FaturadoCentavos.Should().Be(108_000);
        Mes(receita, 2025, 5).Quebras
            .Single(q => q.Periodicidade == "anual")
            .PrevistoCentavos.Should().Be(228_000);
        Mes(receita, 2026, 2).PrevistoCentavos.Should().Be(130_000);
        Mes(receita, 2026, 2).FaturadoCentavos.Should().Be(120_000);
        receita.Meses.Sum(m => m.PrevistoCentavos)
            .Should().Be(478_000);
        receita.Meses.Sum(m => m.FaturadoCentavos)
            .Should().Be(248_000);
        receita.Meses.Sum(m => m.FaturadoCentavos)
            .Should().Be(SomaTitulosHorizonte(
                conn, vendedor.Cliente,
                new DateTime(2025, 4, 1),
                new DateTime(2026, 4, 1)));

        // Carteira vencida: faixas somam o vencido
        // gravado (saldo de principal), por faixa e por
        // estágio.
        var carteira = await CarteiraAsync(
            vendedor.Cliente, referencia);
        carteira.TotalSaldoCentavos.Should().Be(57_000);
        carteira.Faixas.Sum(f => f.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);
        carteira.Estagios.Sum(e => e.TotalSaldoCentavos)
            .Should().Be(carteira.TotalSaldoCentavos);
        carteira.Faixas.Single(f => f.Codigo == "1_15")
            .TotalSaldoCentavos.Should().Be(20_000);
        carteira.Faixas.Single(f => f.Codigo == "16_30")
            .TotalSaldoCentavos.Should().Be(0);
        carteira.Faixas.Single(f => f.Codigo == "31_60")
            .TotalSaldoCentavos.Should().Be(10_000);
        carteira.Faixas.Single(f => f.Codigo == "mais_60")
            .TotalSaldoCentavos.Should().Be(27_000);
        carteira.TotalSaldoCentavos.Should()
            .Be(SomaVencidos(conn, vendedor.Cliente, referencia));

        // Taxa de recuperação da coorte e renovações
        // dos próximos 60 dias, anuais em destaque.
        var taxa = await TaxaAsync(vendedor.Cliente, referencia);
        MesTaxa(taxa, 2025, 1).ValorVencidoCentavos
            .Should().Be(37_000);
        MesTaxa(taxa, 2025, 1).ValorResolvidoCentavos
            .Should().Be(10_000);
        MesTaxa(taxa, 2025, 1).TaxaValorPercentual
            .Should().Be(27.03m);
        MesTaxa(taxa, 2025, 1).TaxaQuantidadePercentual
            .Should().Be(50m);
        MesTaxa(taxa, 2025, 2).TaxaValorPercentual
            .Should().Be(100m);
        MesTaxa(taxa, 2025, 3).TaxaValorPercentual
            .Should().Be(50m);
        MesTaxa(taxa, 2025, 4).EmApuracao.Should().BeTrue();
        taxa.Renovacoes.Should().HaveCount(4);
        taxa.ValorRenovacoesCentavos.Should().Be(265_000);
        taxa.Renovacoes[0].ContratoId.Should()
            .Be(inadimplente.Id);
        taxa.Renovacoes[0].Suspenso.Should().BeTrue();
        taxa.Renovacoes[0].DataRenovacao.Should()
            .Be(new DateTime(2025, 5, 2));
        taxa.Renovacoes
            .Single(r => r.ContratoId == migrante.Id)
            .Periodicidade.Should().Be("anual");
        taxa.Renovacoes
            .Single(r => r.ContratoId == migrante.Id)
            .ValorPeriodoCentavos.Should().Be(108_000);
        taxa.Renovacoes[^1].ContratoId.Should()
            .Be(anualAntigo.Id);
        taxa.Renovacoes[^1].DestaqueAnual.Should().BeTrue();

        // Estágio 5 só na mão humana: sugerido e
        // suspenso aos 103 dias, cancelar sem motivo é
        // recusado e nada muda.
        var sugestoes = await SugestoesAsync(
            vendedor.Cliente, referencia);
        var sugestao = sugestoes.Should().ContainSingle().Subject;
        sugestao.ContratoId.Should().Be(inadimplente.Id);
        sugestao.DiasAtraso.Should().Be(103);
        sugestao.EstagioAplicado.Should().Be(4);
        using (var uow = new UnitOfWork(factory))
        {
            var confirmar = new ConfirmarEstagioHandler(
                new ContratoRepository(factory), uow);
            (await confirmar.HandleAsync(
                    vendedor.Cliente, null, inadimplente.Id,
                    5, null, referencia))
                .Should().BeOfType<
                    ConfirmarEstagioResult.Invalido>();
        }
        (await ReguaAsync(
                vendedor.Cliente, inadimplente.Id, referencia))
            .StatusContrato.Should().NotBe("cancelado");

        // Nenhuma suspensão indevida na trilha: só o
        // inadimplente tem estágio aplicado (3 e depois
        // 4, origem automática); os demais contratos
        // nunca foram tocados pelo job e nenhum
        // cancelamento foi gravado.
        var aplicacoes = Aplicacoes(conn, inadimplente.Id);
        aplicacoes.Select(a => a.Estagio)
            .Should().Equal(3, 4);
        aplicacoes.Should().OnlyContain(
            a => a.Origem == "automatica");
        foreach (var outro in new[]
                 { mensal, anual, anualAntigo, migrante })
        {
            Aplicacoes(conn, outro.Id).Should().BeEmpty();
            EventosTrilha(conn, outro.Id,
                "estagio_aplicado_automatico")
                .Should().Be(0);
        }
        EventosTrilha(conn, inadimplente.Id,
            "estagio_aplicado_automatico").Should().Be(2);
        EventosTrilha(conn, inadimplente.Id,
            "cancelamento_inadimplencia").Should().Be(0);
    }

    private sealed record AplicacaoGravada(
        int Estagio, string Origem);

    private static List<AplicacaoGravada> Aplicacoes(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<AplicacaoGravada>(
            @"SELECT estagio AS Estagio, origem AS Origem
              FROM confirmacao_estagio
              WHERE contrato_id = @Contrato
              ORDER BY confirmado_em, id",
            new { Contrato = contratoId }).AsList();

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.ExecuteScalar<int>(
            @"SELECT COUNT(*)::integer FROM evento_trilha
              WHERE contrato_id = @Contrato
                AND tipo_evento = @Tipo",
            new { Contrato = contratoId, Tipo = tipo });

    private static long SomaTitulosHorizonte(
        NpgsqlConnection conn, Guid vendedor,
        DateTime inicio, DateTime fimExclusivo) =>
        conn.ExecuteScalar<long>(
            @"SELECT COALESCE(SUM(t.valor_centavos), 0)::bigint
              FROM titulo t
              JOIN contrato c ON c.id = t.contrato_id
              WHERE c.id_cliente = @Cliente
                AND t.status IN ('aberto', 'baixado')
                AND t.vencimento >= @Inicio::date
                AND t.vencimento < @Fim::date",
            new
            {
                Cliente = vendedor,
                Inicio = inicio,
                Fim = fimExclusivo,
            });

    private static long SomaVencidos(
        NpgsqlConnection conn, Guid vendedor,
        DateTime referencia) =>
        conn.ExecuteScalar<long>(
            @"SELECT COALESCE(SUM(t.valor_centavos), 0)::bigint
              FROM titulo t
              JOIN contrato c ON c.id = t.contrato_id
              WHERE c.id_cliente = @Cliente
                AND t.status = 'aberto'
                AND t.vencimento < @Referencia::date",
            new { Cliente = vendedor, Referencia = referencia });

    private static void SemearAvisoTolerancia(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        Guid contratoId, Guid tituloId)
    {
        conn.Execute(
            @"INSERT INTO aviso_cobranca
                  (id_cliente, contrato_id, titulo_id, marco,
                   canal, destinatario, resultado, motivo,
                   valor_centavos, vencimento, data_marco,
                   data_referencia, proximo_estagio,
                   proximo_marco_em)
              VALUES
                  (@Cliente, @Contrato, @Titulo, 'tolerancia',
                   'email', 'final@teste.local', 'enviado',
                   NULL, 27000, @Vencimento, @DataMarco,
                   @DataMarco, 3, @ProximoMarco)",
            new
            {
                Cliente = vendedor.Cliente,
                Contrato = contratoId,
                Titulo = tituloId,
                Vencimento = new DateTime(2025, 1, 2),
                DataMarco = new DateTime(2025, 1, 7),
                ProximoMarco = new DateTime(2025, 1, 8),
            });
    }

    private async Task<AplicacaoEstagiosAutomaticosResultado>
        RodarJobEstagiosAsync(DateTime referencia)
    {
        var factory = Factory();
        var servico = new AplicacaoEstagiosAutomaticosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<AplicacaoEstagiosAutomaticosService>
                .Instance);
        return await servico.ExecutarAsync(referencia);
    }

    private async Task<ReguaContratoResult> ReguaAsync(
        Guid vendedor, Guid contratoId, DateTime referencia)
    {
        var handler = new ObterReguaContratoHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId, referencia);
        return resultado.Should()
            .BeOfType<ObterReguaResult.Sucesso>().Subject.Regua;
    }

    private async Task<ReceitaPrevistaResult> ReceitaAsync(
        Guid vendedor, DateTime referencia)
    {
        var handler = new ObterReceitaPrevistaHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, referencia);
        return resultado.Should()
            .BeOfType<ObterReceitaPrevistaResult.Sucesso>()
            .Subject.Receita;
    }

    private async Task<CarteiraVencidaResult> CarteiraAsync(
        Guid vendedor, DateTime referencia)
    {
        var handler = new ObterCarteiraVencidaHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, referencia);
        return resultado.Should()
            .BeOfType<ObterCarteiraVencidaResult.Sucesso>()
            .Subject.Carteira;
    }

    private async Task<TaxaRecuperacaoResult> TaxaAsync(
        Guid vendedor, DateTime referencia)
    {
        var handler = new ObterTaxaRecuperacaoHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, referencia);
        return resultado.Should()
            .BeOfType<ObterTaxaRecuperacaoResult.Sucesso>()
            .Subject.Painel;
    }

    private async Task<IReadOnlyList<SugestaoCancelamentoResult>>
        SugestoesAsync(Guid vendedor, DateTime referencia)
    {
        var handler = new ListarSugestoesCancelamentoHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, referencia);
        return resultado.Should()
            .BeOfType<ListarSugestoesCancelamentoResult.Sucesso>()
            .Subject.Itens;
    }

    private static MesReceitaPrevistaResult Mes(
        ReceitaPrevistaResult painel, int ano, int mes) =>
        painel.Meses.Single(m =>
            m.Mes == new DateTime(ano, mes, 1));

    private static MesTaxaRecuperacaoResult MesTaxa(
        TaxaRecuperacaoResult painel, int ano, int mes) =>
        painel.Meses.Single(m =>
            m.Mes == new DateTime(ano, mes, 1));

    private async Task PagarPrimeiroTituloAsync(
        Guid vendedor, Guid contratoId, long valorCentavos,
        DateTime dataBaixa)
    {
        var titulo = (await TitulosAsync(vendedor, contratoId))
            .Should().ContainSingle().Subject;
        titulo.ValorCentavos.Should().Be(valorCentavos);
        await BaixarAsync(
            vendedor, titulo.Id, valorCentavos, dataBaixa);
    }

    private async Task<IReadOnlyList<TituloResult>> TitulosAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new ListarTitulosContratoHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId);
        return resultado.Should()
            .BeOfType<ListarTitulosContratoResult.Sucesso>()
            .Subject.Titulos;
    }

    private async Task<TituloResult> GerarProximoAsync(
        Guid vendedor, Guid contratoId, DateTime vencimento)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new GerarProximoTituloHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new GerarProximoTituloCommand(
                vendedor, null, contratoId, vencimento));
        return resultado.Should()
            .BeOfType<GerarProximoTituloResult.Sucesso>()
            .Subject.Titulos.Should().ContainSingle().Subject;
    }

    private async Task BaixarAsync(
        Guid vendedor, Guid tituloId, long valorCentavos,
        DateTime dataBaixa)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow);
        (await handler.HandleAsync(new RegistrarBaixaCommand(
                vendedor, null, tituloId, dataBaixa,
                valorCentavos, "pix_manual", null)))
            .Should().BeOfType<RegistrarBaixaResult.Sucesso>();
    }

    private async Task<ContratoDetalheResult> CriarContratoAsync(
        NpgsqlConnection conn, VendedorSemeado vendedor,
        string periodicidade, int quantidade,
        long precoUnitarioCentavos, decimal descontoPercentual,
        DateTime dataInicio)
    {
        var licenca = SemearLicenca(conn, vendedor);
        conn.Execute(
            @"INSERT INTO licenca_usuarios
                  (licenca_id, quantidade_maxima)
              VALUES (@Licenca, @Quantidade)",
            new { Licenca = licenca, Quantidade = quantidade });

        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(
            new CriarContratoCommand(
                IdCliente: vendedor.Cliente,
                IdUsuario: null,
                LicencaId: licenca,
                Tipo: "assinatura",
                Periodicidade: periodicidade,
                DataInicio: dataInicio,
                DiaVencimento: dataInicio.Day,
                PeriodoTesteDias: 0,
                TipoContagem: "usuario",
                QuantidadeContratada: quantidade,
                PrecoUnitarioCentavos: precoUnitarioCentavos,
                DescontoPercentual: descontoPercentual,
                NumeroParcelas: null,
                ReferenciaFiscal: null,
                GerarPrimeiroTituloAutomatico: true,
                PoliticaPosQuitacao: "fim_vigencia_anterior",
                RegraAmpliacao: "proximo_titulo",
                RegraTransferencia: "transferencia_gratuita",
                PoliticaDevolucao: "proporcional",
                Regua: new ReguaEscolha(
                    DiasCarencia: 5,
                    DiasAteRestrito: 8,
                    DiasAteSuspensao: 15,
                    PrazoXDias: 30,
                    DiasAteCancelamento: 90)));
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
    }

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private DbConnectionFactory Factory() =>
        new(_connectionString);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente
                  (id, razao_social, tipo_inscricao,
                   numero_inscricao, email,
                   modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, TRUE)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO cliente_final
                  (id, id_cliente, razao_social, tipo_inscricao,
                   numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1,
                      @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = cliente, Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });
        conn.Execute(
            @"INSERT INTO aplicacao
                  (id, id_cliente, titulo, id_tipo_licenca)
              VALUES (@Id, @Cliente, 'Aplicação Teste', @Tipo)",
            new { Id = aplicacao, Cliente = cliente, Tipo = TipoPeriodo });

        return new VendedorSemeado(cliente, clienteFinal, aplicacao);
    }

    private static Guid SemearLicenca(
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final
                  (id, id_cliente, razao_social, tipo_inscricao,
                   numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 1,
                      @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Doc = sufixo,
                Email = $"final{sufixo}@teste.local",
            });

        var licenca = Guid.NewGuid();
        conn.Execute(
            @"INSERT INTO licenca
                  (id, id_cliente, id_cliente_final, id_aplicativo)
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
