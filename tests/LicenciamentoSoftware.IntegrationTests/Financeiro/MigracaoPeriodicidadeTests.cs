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
/// Migração de periodicidade (Fase 5, tarefa 5.6,
/// issue #308, teste T5.6.1; decisão H7 e leituras
/// A5/A6): a plataforma lista os elegíveis dos dados
/// reais (mensal ativo, em dia, com período pago e
/// fora do teste), o vendedor define o desconto e
/// comunica a oferta fora da plataforma, e a troca
/// registrada vale só do período seguinte — título já
/// gerado nunca muda e a receita prevista dos meses
/// seguintes reflete a nova periodicidade sem
/// reescrever o passado.
///
/// Exemplo fechado (datas passadas e determinísticas):
/// mensal de R$ 100,00, início em 10/01/2025, janeiro
/// pago e título de fevereiro gerado a R$ 100,00. Em
/// 05/02/2025 ele é elegível; o vendedor registra o
/// anual com unitário de R$ 90,00. O título de
/// fevereiro continua R$ 100,00, o previsto de
/// fevereiro continua mensal de R$ 100,00, o de março
/// já é anual de R$ 1.080,00, e o próximo título nasce
/// anual a R$ 1.080,00 cobrindo 10/03/2025 a
/// 09/03/2026.
///
/// Pré-requisito: PostgreSQL acessível via variável de
/// ambiente ConnectionStrings__DefaultConnection (mesmo
/// padrão dos demais testes de integração).
/// </summary>
[Trait("Category", "Integration")]
public class MigracaoPeriodicidadeTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private bool _disposed;

    public MigracaoPeriodicidadeTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_migracao_{Guid.NewGuid():N}";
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

    // T5.6.1 (exemplo fechado) — lista sai dos
    // contratos reais, aplicar muda só o período
    // seguinte, título gerado intacto e projeção dos
    // meses seguintes na nova periodicidade, antes e
    // depois de o título anual nascer.
    [Fact]
    public async Task T561_MensalCemEmDia_AnualMilEOitentaSeguinte_TituloIntactoProjecaoReflete()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 1, 10),
            periodoTesteDias: 0);
        var janeiro = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        janeiro.ValorCentavos.Should().Be(10_000);
        await BaixarAsync(
            vendedor.Cliente, janeiro.Id, 10_000,
            new DateTime(2025, 1, 10));
        var fevereiro = await GerarProximoAsync(
            vendedor.Cliente, contrato.Id,
            new DateTime(2025, 2, 10));
        fevereiro.ValorCentavos.Should().Be(10_000);
        fevereiro.PeriodoInicio.Should()
            .Be(new DateTime(2025, 2, 10));
        fevereiro.PeriodoFim.Should()
            .Be(new DateTime(2025, 3, 9));

        // 05/02/2025: elegível, com os valores da troca.
        var elegivel = (await ElegiveisAsync(
                vendedor.Cliente, incluirInelegiveis: false,
                new DateTime(2025, 2, 5)))
            .Should().ContainSingle().Subject;
        elegivel.ContratoId.Should().Be(contrato.Id);
        elegivel.Elegivel.Should().BeTrue();
        elegivel.MotivosInelegibilidade.Should().BeEmpty();
        elegivel.PeriodicidadeAtual.Should().Be("mensal");
        elegivel.PrecoUnitarioAtualCentavos.Should().Be(10_000);
        elegivel.ValorPeriodoAtualCentavos.Should().Be(10_000);
        elegivel.PeriodosPagos.Should().Be(1);
        elegivel.ProximoPeriodoInicio.Should()
            .Be(new DateTime(2025, 3, 10));
        elegivel.PeriodicidadePendente.Should().BeNull();

        // Vendedor registra o anual a R$ 90,00/mês.
        var registro = await AplicarAsync(
            vendedor.Cliente, contrato.Id, "anual", 9_000, 0m,
            new DateTime(2025, 2, 5));
        var registrado = registro.Should()
            .BeOfType<AplicarMigracaoPeriodicidadeResult.Sucesso>()
            .Subject.Resultado;
        registrado.PeriodicidadeAtual.Should().Be("mensal");
        registrado.PeriodicidadeNova.Should().Be("anual");
        registrado.ValorPeriodoAtualCentavos.Should().Be(10_000);
        registrado.ValorPeriodoSeguinteCentavos
            .Should().Be(108_000);
        registrado.ProximoPeriodoInicio.Should()
            .Be(new DateTime(2025, 3, 10));

        // Nada vigente mudou: contrato segue mensal e o
        // título de fevereiro continua R$ 100,00.
        var detalhe = await DetalheAsync(
            vendedor.Cliente, contrato.Id);
        detalhe.Periodicidade.Should().Be("mensal");
        detalhe.PrecoUnitarioCentavos.Should().Be(10_000);
        detalhe.ValorPeriodoCentavos.Should().Be(10_000);
        detalhe.PeriodicidadePendente.Should().Be("anual");
        detalhe.PrecoUnitarioPendenteCentavos.Should().Be(9_000);
        var titulos = await TitulosAsync(
            vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(2);
        titulos[1].Id.Should().Be(fevereiro.Id);
        titulos[1].ValorCentavos.Should().Be(10_000);
        titulos[1].Status.Should().Be("aberto");

        // Projeção em 05/02: fevereiro mensal de
        // R$ 100,00 (previsto e faturado), março anual
        // de R$ 1.080,00 só no previsto, e nenhum mês
        // seguinte projeta mensal de novo.
        var painel = await ReceitaAsync(
            vendedor.Cliente, new DateTime(2025, 2, 5));
        Mes(painel, 2025, 2).PrevistoCentavos.Should().Be(10_000);
        Mes(painel, 2025, 2).FaturadoCentavos.Should().Be(10_000);
        Mes(painel, 2025, 2).Quebras.Should().ContainSingle()
            .Subject.Periodicidade.Should().Be("mensal");
        Mes(painel, 2025, 3).PrevistoCentavos.Should().Be(108_000);
        Mes(painel, 2025, 3).FaturadoCentavos.Should().Be(0);
        Mes(painel, 2025, 3).Quebras.Should().ContainSingle()
            .Subject.Periodicidade.Should().Be("anual");
        painel.Meses.Skip(2).Should().OnlyContain(
            m => m.PrevistoCentavos == 0
                 && m.FaturadoCentavos == 0);

        // Próximo título nasce anual a R$ 1.080,00 e a
        // troca entra no contrato; fevereiro intacto.
        var anual = await GerarProximoAsync(
            vendedor.Cliente, contrato.Id,
            new DateTime(2025, 3, 10));
        anual.ValorCentavos.Should().Be(108_000);
        anual.MesesFotografados.Should().Be(12);
        anual.PrecoUnitarioCentavos.Should().Be(9_000);
        anual.PeriodoInicio.Should().Be(new DateTime(2025, 3, 10));
        anual.PeriodoFim.Should().Be(new DateTime(2026, 3, 9));
        var depois = await DetalheAsync(
            vendedor.Cliente, contrato.Id);
        depois.Periodicidade.Should().Be("anual");
        depois.PrecoUnitarioCentavos.Should().Be(9_000);
        depois.ValorPeriodoCentavos.Should().Be(108_000);
        depois.PeriodicidadePendente.Should().BeNull();
        depois.InicioCicloAtual.Should()
            .Be(new DateTime(2025, 3, 10));
        (await TitulosAsync(vendedor.Cliente, contrato.Id))[1]
            .ValorCentavos.Should().Be(10_000);

        // Projeção depois da virada, ainda em fevereiro:
        // fevereiro segue mensal de R$ 100,00 e março
        // anual de R$ 1.080,00, agora também faturado —
        // o passado não foi reescrito.
        var painelDepois = await ReceitaAsync(
            vendedor.Cliente, new DateTime(2025, 2, 20));
        Mes(painelDepois, 2025, 2).PrevistoCentavos
            .Should().Be(10_000);
        Mes(painelDepois, 2025, 2).FaturadoCentavos
            .Should().Be(10_000);
        Mes(painelDepois, 2025, 3).PrevistoCentavos
            .Should().Be(108_000);
        Mes(painelDepois, 2025, 3).FaturadoCentavos
            .Should().Be(108_000);
        Mes(painelDepois, 2025, 3).Quebras.Should()
            .ContainSingle().Subject.Periodicidade
            .Should().Be("anual");

        // Contrato anual sai da lista de mensais.
        (await ElegiveisAsync(
                vendedor.Cliente, incluirInelegiveis: true,
                new DateTime(2025, 3, 15)))
            .Should().BeEmpty();

        // Trilha: registro e aplicação, com valor
        // antigo, novo e o motivo da leitura A6.
        var eventos = EventosMigracao(conn, contrato.Id);
        eventos.Should().HaveCount(2);
        eventos.Should().OnlyContain(e =>
            e.Descricao.Contains(
                "migração de periodicidade",
                StringComparison.Ordinal));
        eventos[0].DadosDepois.Should().Contain("108000");
        eventos[0].DadosDepois.Should().Contain("10000");
        eventos[1].Descricao.Should().Contain("aplicada");
    }

    // T5.6.1 (elegibilidade A5) — vencido, em teste e
    // sem período pago ficam fora da lista padrão e
    // aparecem com motivos quando o vendedor pede;
    // incluir um vencido de propósito registra a troca
    // (decisão dele, na trilha), teste não troca, e
    // excluir é simplesmente não aplicar. Cancelar a
    // pendência desfaz sem tocar no vigente.
    [Fact]
    public async Task Elegibilidade_VencidoTesteSemPagoFora_IncluirVencidoECancelarPendente()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);

        // Vencido e sem período pago: início 10/01,
        // título aberto vencido em 15/02.
        var vencido = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 1, 10),
            periodoTesteDias: 0);
        // Em teste: início 10/02, 30 dias de teste,
        // título pago para isolar o motivo.
        var emTeste = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 2, 10),
            periodoTesteDias: 30);
        var tituloTeste = (await TitulosAsync(
                vendedor.Cliente, emTeste.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, tituloTeste.Id, 10_000,
            new DateTime(2025, 2, 10));
        // Sem período pago, mas em dia em 05/02:
        // início 10/02, título a vencer.
        var semPago = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 2, 10),
            periodoTesteDias: 0);
        // Anual em dia e pago: não é mensal, nunca lista.
        var anual = await CriarContratoAsync(
            conn, vendedor, periodicidade: "anual",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 1, 10),
            periodoTesteDias: 0);
        var tituloAnual = (await TitulosAsync(
                vendedor.Cliente, anual.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, tituloAnual.Id, 120_000,
            new DateTime(2025, 1, 10));

        var referencia = new DateTime(2025, 2, 15);
        (await ElegiveisAsync(
                vendedor.Cliente, incluirInelegiveis: false,
                referencia))
            .Should().BeEmpty();

        var todos = await ElegiveisAsync(
            vendedor.Cliente, incluirInelegiveis: true,
            referencia);
        todos.Should().HaveCount(3);
        todos.Should().OnlyContain(i => !i.Elegivel);
        todos.Single(i => i.ContratoId == vencido.Id)
            .MotivosInelegibilidade.Should()
            .Contain("com título vencido")
            .And.Contain("sem período pago");
        todos.Single(i => i.ContratoId == emTeste.Id)
            .MotivosInelegibilidade.Should()
            .ContainSingle().Which
            .Should().Be("em período de teste");
        todos.Single(i => i.ContratoId == semPago.Id)
            .MotivosInelegibilidade.Should()
            .Contain("sem período pago");

        // Teste não troca nem incluído de propósito.
        (await AplicarAsync(
                vendedor.Cliente, emTeste.Id, "anual",
                9_000, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Invalido>();

        // Incluir o vencido de propósito registra; o
        // excluído (semPago) fica sem pendência.
        (await AplicarAsync(
                vendedor.Cliente, vencido.Id, "anual",
                9_000, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Sucesso>();
        (await DetalheAsync(vendedor.Cliente, vencido.Id))
            .PeriodicidadePendente.Should().Be("anual");
        (await DetalheAsync(vendedor.Cliente, semPago.Id))
            .PeriodicidadePendente.Should().BeNull();

        // Cancelar a pendência desfaz sem tocar no
        // vigente; cancelar de novo é recusado.
        (await CancelarAsync(vendedor.Cliente, vencido.Id))
            .Should().BeOfType<
                CancelarMigracaoPendenteResult.Sucesso>();
        var detalhe = await DetalheAsync(
            vendedor.Cliente, vencido.Id);
        detalhe.Periodicidade.Should().Be("mensal");
        detalhe.PeriodicidadePendente.Should().BeNull();
        (await CancelarAsync(vendedor.Cliente, vencido.Id))
            .Should().BeOfType<
                CancelarMigracaoPendenteResult.Invalido>();
    }

    // T5.6.1 (job automático + redução pendente) — a
    // geração automática aplica a troca igual ao botão
    // manual, junto com a redução de quantidade
    // pendente: 3 x R$ 100,00 com 10% (R$ 270,00/mês)
    // reduz para 2 e migra para anual a R$ 90,00 com
    // 10% — próximo título de R$ 1.944,00.
    [Fact]
    public async Task JobAutomatico_AplicaTrocaComReducaoPendente()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 3, precoUnitarioCentavos: 10_000,
            descontoPercentual: 10m,
            dataInicio: new DateTime(2025, 1, 10),
            periodoTesteDias: 0);
        var janeiro = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        janeiro.ValorCentavos.Should().Be(27_000);
        await BaixarAsync(
            vendedor.Cliente, janeiro.Id, 27_000,
            new DateTime(2025, 1, 10));
        var fevereiro = await GerarProximoAsync(
            vendedor.Cliente, contrato.Id,
            new DateTime(2025, 2, 10));
        fevereiro.ValorCentavos.Should().Be(27_000);

        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var quantidade = new AlterarQuantidadeHandler(
                new ContratoRepository(factory), uow);
            (await quantidade.HandleAsync(
                    new AlterarQuantidadeCommand(
                        vendedor.Cliente, null, contrato.Id, 2,
                        new DateTime(2025, 2, 5), null, null)))
                .Should().BeOfType<AlterarQuantidadeResult.Sucesso>();
        }
        (await AplicarAsync(
                vendedor.Cliente, contrato.Id, "anual",
                9_000, 10m, new DateTime(2025, 2, 5)))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Sucesso>()
            .Subject.Resultado.ValorPeriodoSeguinteCentavos
            .Should().Be(194_400);

        // Job em 05/03/2025: vencimento 10/03 dentro da
        // antecedência de 10 dias, título anual nasce.
        var servico = new GeracaoAutomaticaTitulosService(
            new ContratoRepository(factory),
            () => new UnitOfWork(factory),
            NullLogger<GeracaoAutomaticaTitulosService>.Instance);
        (await servico.ExecutarAsync(new DateTime(2025, 3, 5)))
            .TitulosGerados.Should().Be(1);

        var titulos = await TitulosAsync(
            vendedor.Cliente, contrato.Id);
        titulos.Should().HaveCount(3);
        titulos[1].ValorCentavos.Should().Be(27_000);
        titulos[2].ValorCentavos.Should().Be(194_400);
        titulos[2].QuantidadeFotografada.Should().Be(2);
        titulos[2].MesesFotografados.Should().Be(12);
        titulos[2].PeriodoInicio.Should()
            .Be(new DateTime(2025, 3, 10));
        titulos[2].PeriodoFim.Should()
            .Be(new DateTime(2026, 3, 9));

        var detalhe = await DetalheAsync(
            vendedor.Cliente, contrato.Id);
        detalhe.Periodicidade.Should().Be("anual");
        detalhe.QuantidadeContratada.Should().Be(2);
        detalhe.QuantidadePendente.Should().BeNull();
        detalhe.PeriodicidadePendente.Should().BeNull();
        detalhe.ValorPeriodoCentavos.Should().Be(194_400);
    }

    // Validações e isolamento entre vendedores (D7);
    // flag desligada não bloqueia lista nem aplicação.
    [Fact]
    public async Task Validacoes_IsolamentoEFlagDesligadaNaoBloqueia()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoAsync(
            conn, vendedor, periodicidade: "mensal",
            quantidade: 1, precoUnitarioCentavos: 10_000,
            descontoPercentual: 0m,
            dataInicio: new DateTime(2025, 1, 10),
            periodoTesteDias: 0);
        var titulo = (await TitulosAsync(
                vendedor.Cliente, contrato.Id))
            .Should().ContainSingle().Subject;
        await BaixarAsync(
            vendedor.Cliente, titulo.Id, 10_000,
            new DateTime(2025, 1, 10));
        var referencia = new DateTime(2025, 1, 20);

        (await AplicarAsync(
                vendedor.Cliente, contrato.Id, "mensal",
                9_000, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Invalido>();
        (await AplicarAsync(
                vendedor.Cliente, contrato.Id, "semanal",
                9_000, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Invalido>();
        (await AplicarAsync(
                vendedor.Cliente, contrato.Id, "anual",
                0, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Invalido>();
        (await AplicarAsync(
                vendedor.Cliente, contrato.Id, "anual",
                9_000, 101m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Invalido>();

        // Outro vendedor não vê nem aplica.
        (await ElegiveisAsync(
                outro.Cliente, incluirInelegiveis: true,
                referencia))
            .Should().BeEmpty();
        (await AplicarAsync(
                outro.Cliente, contrato.Id, "anual",
                9_000, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.NaoEncontrado>();

        // Flag desligada depois de criado: lista e
        // aplicação continuam normais (sem controle).
        conn.Execute(
            @"UPDATE cliente
              SET modulo_financeiro_ativo = FALSE
              WHERE id = @Cliente",
            new { Cliente = vendedor.Cliente });
        var lista = new ListarElegiveisMigracaoHandler(
            new ContratoRepository(Factory()));
        (await lista.HandleAsync(
                vendedor.Cliente, true, referencia))
            .Should().BeOfType<
                ListarElegiveisMigracaoResult.Sucesso>()
            .Which.Itens.Should().ContainSingle()
            .Which.ContratoId.Should().Be(contrato.Id);
        (await AplicarAsync(
                vendedor.Cliente, contrato.Id, "anual",
                9_000, 0m, referencia))
            .Should().BeOfType<
                AplicarMigracaoPeriodicidadeResult.Sucesso>();
    }

    private sealed record EventoMigracao(
        string Descricao, string DadosDepois);

    private static List<EventoMigracao> EventosMigracao(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.Query<EventoMigracao>(
            @"SELECT descricao AS Descricao,
                     dados_depois::text AS DadosDepois
              FROM evento_trilha
              WHERE contrato_id = @Contrato
                AND tipo_evento = 'migracao_periodicidade'
              ORDER BY criado_em, id",
            new { Contrato = contratoId }).AsList();

    private async Task<IReadOnlyList<ContratoElegivelMigracaoResult>>
        ElegiveisAsync(
            Guid vendedor, bool incluirInelegiveis,
            DateTime referencia)
    {
        var handler = new ListarElegiveisMigracaoHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, incluirInelegiveis, referencia);
        return resultado.Should()
            .BeOfType<ListarElegiveisMigracaoResult.Sucesso>()
            .Subject.Itens;
    }

    private async Task<AplicarMigracaoPeriodicidadeResult>
        AplicarAsync(
            Guid vendedor, Guid contratoId, string? destino,
            long precoNovoCentavos, decimal descontoNovo,
            DateTime referencia)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new AplicarMigracaoPeriodicidadeHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId, destino,
            precoNovoCentavos, descontoNovo, referencia);
    }

    private async Task<CancelarMigracaoPendenteResult>
        CancelarAsync(Guid vendedor, Guid contratoId)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new CancelarMigracaoPendenteHandler(
            new ContratoRepository(factory), uow);
        return await handler.HandleAsync(
            vendedor, null, contratoId);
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

    private static MesReceitaPrevistaResult Mes(
        ReceitaPrevistaResult painel, int ano, int mes) =>
        painel.Meses.Single(m =>
            m.Mes == new DateTime(ano, mes, 1));

    private async Task<ContratoDetalheResult> DetalheAsync(
        Guid vendedor, Guid contratoId)
    {
        var handler = new BuscarContratoPorIdHandler(
            new ContratoRepository(Factory()));
        var resultado = await handler.HandleAsync(
            vendedor, contratoId);
        return resultado.Should()
            .BeOfType<BuscarContratoResult.Sucesso>()
            .Subject.Contrato;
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
        DateTime dataInicio, int periodoTesteDias)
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
                PeriodoTesteDias: periodoTesteDias,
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
        NpgsqlConnection conn, bool moduloAtivo)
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
              VALUES (@Id, 'Vendedor Teste', 1, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente, Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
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
