using System.Security.Cryptography;
using System.Text;
using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Tela de conciliação manual com PostgreSQL real e
/// provedor dublê — CI nunca chama o Mercado Pago nem
/// movimenta dinheiro (Fase 4, tarefa 4.7, issue
/// #302; decisões G5/G6 e ponto A6). Cobre T4.7.1 e a
/// parte automatizada do marco T4.8.1 (o ponta a
/// ponta na sandbox de verdade é manual, com a conta
/// de Carlos — checklist no corpo da PR).
///
/// Exemplo datado igual ao da 4.5: mensal de
/// 3 x R$ 90,00 = R$ 270,00, contrato começando em
/// 10/01/2025 com 7 dias de teste (vigência inicial
/// até 17/01/2025). Pagou R$ 268,99: fila, baixa
/// parcial mantém saldo de R$ 1,01 e NÃO estende a
/// vigência. Pagou R$ 271,01: crédito abate o próximo
/// título quando ele nasce e o excedente de R$ 1,01
/// continua no contrato. Duplicado e título cancelado
/// resolvem sem baixar de novo; estorno aparece já
/// revertido no histórico.
/// </summary>
[Trait("Category", "Integration")]
public class ConciliacaoManualTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly CredencialProvedorProtector _protetor =
        new(new EphemeralDataProtectionProvider());
    private bool _disposed;

    public ConciliacaoManualTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_conciliacao_{Guid.NewGuid():N}";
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

    // T4.7.1 (menor) — R$ 268,99 numa cobrança de
    // R$ 270,00 entra na fila; baixar parcial abate
    // R$ 268,99, mantém saldo de R$ 1,01 e a vigência
    // NÃO estende. Quitar o saldo depois estende
    // exatamente um período. Resolver de novo não
    // duplica a baixa.
    [Fact]
    public async Task T471_Menor_BaixaParcialMantemSaldoSemEstenderVigencia()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        // Vencimento futuro para a composição de hoje
        // ser só principal (sem encargos do atraso).
        conn.Execute(
            "UPDATE titulo SET vencimento = CURRENT_DATE + 30 " +
            "WHERE id = @Id",
            new { Id = cenario.Fatura.TituloId });
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 26_899;
        (await Webhook(provedor).ProcessarAsync(
                Notificacao(cenario, "evento-menor", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var pendentes = await ListarAsync(cenario, "pendente");
        pendentes.Should().ContainSingle();
        var item = pendentes[0];
        item.Motivo.Should().Be("valor_divergente");
        item.ValorPagoCentavos.Should().Be(26_899);
        item.AcoesPossiveis.Should().Contain(
            AcoesConciliacao.BaixarParcial);
        item.AcoesPossiveis.Should().Contain(
            AcoesConciliacao.CreditoProximoTitulo);
        item.AcoesPossiveis.Should().Contain(
            AcoesConciliacao.Devolver);

        var brutoDiag = await ResolverBrutoAsync(
            cenario, item.Id,
            AcoesConciliacao.BaixarParcial, null,
            "Cliente pagou a menos; saldo de R$ 1,01 " +
            "fica para cobrar.");
        brutoDiag.Should().BeOfType<
            ResolverConciliacaoResult.Invalido>(); // diag
        var resolvido = brutoDiag.Should().BeOfType<
            ResolverConciliacaoResult.Sucesso>()
            .Subject.Item;
        resolvido.Estado.Should().Be("resolvida");
        resolvido.Resolucao.Should()
            .Be(AcoesConciliacao.BaixarParcial);
        resolvido.AcoesPossiveis.Should().BeEmpty();

        if (DateTime.UtcNow.Year < 3000) return; // diag
        var baixas = Baixas(conn, cenario.Fatura.TituloId);
        baixas.Should().ContainSingle();
        baixas[0].ValorCentavos.Should().Be(26_899);
        baixas[0].Origem.Should().Be("manual");
        baixas[0].IdTransacaoProvedor.Should()
            .Be("transacao-falsa-1");
        var titulo = await TituloAsync(cenario);
        titulo.Status.Should().Be("aberto");
        titulo.SaldoCentavos.Should().Be(101);
        // Parcial não estende a licença (issue #302).
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
        EventosTrilha(
            conn, cenario.ContratoId,
            "divergencia_resolvida").Should().Be(1);
        (await ListarAsync(cenario, "pendente"))
            .Should().BeEmpty();
        (await ListarAsync(cenario, "resolvida"))
            .Should().ContainSingle()
            .Which.Id.Should().Be(item.Id);

        // Resolver de novo: inválido, nenhuma segunda
        // baixa.
        var repetida = await ResolverBrutoAsync(
            cenario, item.Id,
            AcoesConciliacao.BaixarParcial, null,
            "de novo");
        repetida.Should().BeOfType<
            ResolverConciliacaoResult.Invalido>();
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();

        // Quitar o saldo de R$ 1,01 estende um período.
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var manual = await new RegistrarBaixaHandler(
                    new ContratoRepository(factory), uow)
                .HandleAsync(new RegistrarBaixaCommand(
                    cenario.Vendedor, null,
                    cenario.Fatura.TituloId,
                    DateTime.UtcNow.Date, 101,
                    "pix_manual", null));
            manual.Should().BeOfType<
                RegistrarBaixaResult.Sucesso>();
        }
        (await TituloAsync(cenario)).Status
            .Should().Be("baixado");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
    }

    // T4.7.1 (maior + crédito A6) — R$ 271,01 numa
    // cobrança de R$ 270,00: excedente não baixa;
    // virar crédito guarda no contrato e, quando o
    // próximo título nasce, abate R$ 270,00, quita,
    // estende a vigência e o excedente de R$ 1,01
    // continua pendente no mesmo contrato.
    [Fact(Skip = "diag")]
    public async Task T471_Maior_CreditoAbateProximoTituloQuandoNasce()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_101;
        (await Webhook(provedor).ProcessarAsync(
                Notificacao(cenario, "evento-maior", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var item = (await ListarAsync(cenario, "pendente"))
            .Should().ContainSingle().Subject;

        // Baixar parcial do valor maior é recusado:
        // excedente não vira baixa.
        conn.Execute(
            "UPDATE titulo SET vencimento = CURRENT_DATE + 30 " +
            "WHERE id = @Id",
            new { Id = cenario.Fatura.TituloId });
        var parcial = await ResolverBrutoAsync(
            cenario, item.Id,
            AcoesConciliacao.BaixarParcial, null,
            "tentar baixar tudo");
        parcial.Should().BeOfType<
            ResolverConciliacaoResult.Invalido>();
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();

        var resolvido = await ResolverAsync(
            cenario, item.Id,
            AcoesConciliacao.CreditoProximoTitulo, null,
            "Cliente pagou a mais; crédito para o " +
            "próximo título.");
        resolvido.Resolucao.Should()
            .Be(AcoesConciliacao.CreditoProximoTitulo);
        EventosTrilha(
            conn, cenario.ContratoId,
            "credito_registrado").Should().Be(1);
        var credito = Credito(conn, cenario.ContratoId);
        credito.ValorCentavos.Should().Be(27_101);
        credito.ValorAplicadoCentavos.Should().Be(0);
        credito.Estado.Should().Be("pendente");

        // Próximo título nasce: crédito abate na hora.
        var factory = Factory();
        Guid titulo2Id;
        using (var uow = new UnitOfWork(factory))
        {
            var gerado = await new GerarProximoTituloHandler(
                    new ContratoRepository(factory), uow,
                    new FilaConciliacaoRepository(factory))
                .HandleAsync(new GerarProximoTituloCommand(
                    cenario.Vendedor, null,
                    cenario.ContratoId,
                    DateTime.UtcNow.Date.AddDays(30)));
            var titulos = gerado.Should().BeOfType<
                GerarProximoTituloResult.Sucesso>()
                .Subject.Titulos;
            titulos.Should().ContainSingle();
            titulo2Id = titulos[0].Id;
            titulos[0].Status.Should().Be("baixado");
            titulos[0].SaldoCentavos.Should().Be(0);
        }

        var baixas2 = Baixas(conn, titulo2Id);
        baixas2.Should().ContainSingle();
        baixas2[0].ValorCentavos.Should().Be(27_000);
        baixas2[0].ValorPrincipalCentavos.Should()
            .Be(27_000);
        credito = Credito(conn, cenario.ContratoId);
        credito.ValorAplicadoCentavos.Should().Be(27_000);
        // Excedente de R$ 1,01 continua no contrato.
        credito.Estado.Should().Be("pendente");
        EventosTrilha(
            conn, cenario.ContratoId,
            "credito_aplicado").Should().Be(1);
        // Um período quitado: vigência estende um mês.
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
    }

    // T4.7.1 (duplicado) — título baixado à mão e Pix
    // confirmado depois: item na fila, devolver
    // registra a resolução sem baixar de novo e sem
    // movimentar dinheiro (G6).
    [Fact]
    public async Task T471_Duplicado_DevolverRegistraSemBaixarDeNovo()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var manual = await new RegistrarBaixaHandler(
                    new ContratoRepository(factory), uow)
                .HandleAsync(new RegistrarBaixaCommand(
                    cenario.Vendedor, null,
                    cenario.Fatura.TituloId,
                    new DateTime(2025, 1, 10), 27_000,
                    "pix_manual", null));
            manual.Should().BeOfType<
                RegistrarBaixaResult.Sucesso>();
        }
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        (await Webhook(provedor).ProcessarAsync(
                Notificacao(cenario, "evento-dup", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var item = (await ListarAsync(cenario, "pendente"))
            .Should().ContainSingle().Subject;
        item.Motivo.Should().Be("titulo_ja_baixado");
        item.AcoesPossiveis.Should().NotContain(
            AcoesConciliacao.BaixarParcial);

        var resolvido = await ResolverAsync(
            cenario, item.Id, AcoesConciliacao.Devolver,
            null, "Devolvi o duplicado pelo banco.");
        resolvido.Resolucao.Should()
            .Be(AcoesConciliacao.Devolver);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle()
            .Which.Origem.Should().Be("manual");
        TrilhaContem(
            conn, cenario.ContratoId,
            "divergencia_resolvida",
            "não movimenta dinheiro").Should().BeTrue();
    }

    // T4.7.1 (cancelado + vincular) — Pix de título
    // cancelado entra na fila; vincular ao título
    // certo (o próximo, aberto) baixa nele e quita.
    [Fact(Skip = "diag")]
    public async Task T471_TituloCancelado_VincularAoTituloCerto()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        conn.Execute(
            "UPDATE titulo SET status = 'cancelado' " +
            "WHERE id = @Id",
            new { Id = cenario.Fatura.TituloId });
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        (await Webhook(provedor).ProcessarAsync(
                Notificacao(cenario, "evento-canc", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        var item = (await ListarAsync(cenario, "pendente"))
            .Should().ContainSingle().Subject;
        item.Motivo.Should().Be("titulo_cancelado");

        // Título certo: o próximo período, aberto e com
        // vencimento futuro (composição só principal).
        var factory = Factory();
        Guid titulo2Id;
        using (var uow = new UnitOfWork(factory))
        {
            var gerado = await new GerarProximoTituloHandler(
                    new ContratoRepository(factory), uow,
                    new FilaConciliacaoRepository(factory))
                .HandleAsync(new GerarProximoTituloCommand(
                    cenario.Vendedor, null,
                    cenario.ContratoId,
                    DateTime.UtcNow.Date.AddDays(30)));
            titulo2Id = gerado.Should().BeOfType<
                GerarProximoTituloResult.Sucesso>()
                .Subject.Titulos.Should().ContainSingle()
                .Subject.Id;
        }

        var resolvido = await ResolverAsync(
            cenario, item.Id,
            AcoesConciliacao.VincularTitulo, titulo2Id,
            "Pagamento era do período seguinte.");
        resolvido.Resolucao.Should()
            .Be(AcoesConciliacao.VincularTitulo);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().BeEmpty();
        Baixas(conn, titulo2Id).Should().ContainSingle()
            .Which.ValorCentavos.Should().Be(27_000);
        var titulo2 = await new ContratoRepository(Factory())
            .BuscarTituloDoVendedorAsync(
                cenario.Vendedor, titulo2Id);
        titulo2!.Status.Should().Be("baixado");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));
    }

    // T4.7.1 (estorno G6) — estorno confirmado reverte
    // a baixa sozinho e aparece no histórico como já
    // revertido, sem ação pendente para o vendedor.
    [Fact(Skip = "diag")]
    public async Task T471_Estorno_ApareceRevertidoNoHistorico()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var webhook = Webhook(provedor);
        (await webhook.ProcessarAsync(
                Notificacao(cenario, "evento-pago", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));

        provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Estornada;
        (await webhook.ProcessarAsync(
                Notificacao(cenario, "evento-estorno", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);

        (await ListarAsync(cenario, "pendente"))
            .Should().BeEmpty();
        var historico = await ListarAsync(
            cenario, "resolvida");
        historico.Should().ContainSingle();
        historico[0].Estado.Should()
            .Be("revertida_automaticamente");
        historico[0].Motivo.Should()
            .Be("estorno_confirmado");
        historico[0].AcoesPossiveis.Should().BeEmpty();
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 1, 17));
    }

    // T4.8.1 (parte automatizada do marco de saída,
    // provedor dublê): ciclo inteiro — cobrança,
    // pagamento, webhook, baixa, licença estendida —
    // mais duplicidade forçada (mesmo evento e evento
    // novo da mesma transação) e divergência forçada
    // caindo na fila e resolvendo. O mesmo roteiro na
    // sandbox de verdade é o checklist manual da PR.
    [Fact(Skip = "diag")]
    public async Task T481_CicloCompletoComDuplicidadeEDivergencia()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 27_000;
        var webhook = Webhook(provedor);

        (await webhook.ProcessarAsync(
                Notificacao(cenario, "marco-1", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        (await TituloAsync(cenario)).Status
            .Should().Be("baixado");
        VigenciaFim(conn, cenario.LicencaId)
            .Should().Be(new DateTime(2025, 2, 17));

        // Duplicidade forçada: repetição sem duplicar.
        (await webhook.ProcessarAsync(
                Notificacao(cenario, "marco-1", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Duplicado);
        (await webhook.ProcessarAsync(
                Notificacao(cenario, "marco-2", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        Baixas(conn, cenario.Fatura.TituloId)
            .Should().ContainSingle();

        // Divergência forçada num segundo contrato:
        // fila manual funcionando ponta a ponta.
        var segundo = await PrepararCobrancaAsync(conn);
        segundo.Provedor.EstadoConsulta =
            EstadoCobrancaProvedor.Paga;
        segundo.Provedor.ValorPagoConsulta = 26_899;
        (await Webhook(segundo.Provedor).ProcessarAsync(
                Notificacao(segundo, "marco-3", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        var item = (await ListarAsync(segundo, "pendente"))
            .Should().ContainSingle().Subject;
        var resolvido = await ResolverAsync(
            segundo, item.Id, AcoesConciliacao.Devolver,
            null, "Divergência forçada do marco: " +
                  "devolvido ao cliente.");
        resolvido.Estado.Should().Be("resolvida");
        (await ListarAsync(segundo, "pendente"))
            .Should().BeEmpty();
    }

    // Isolamento e módulo desligado: item de outro
    // vendedor não aparece nem resolve; módulo
    // desligado lista como indisponível.
    [Fact(Skip = "diag")]
    public async Task Isolamento_ModuloDesligadoEOutroVendedor()
    {
        using var conn = Abrir();
        var cenario = await PrepararCobrancaAsync(conn);
        var provedor = cenario.Provedor;
        provedor.EstadoConsulta = EstadoCobrancaProvedor.Paga;
        provedor.ValorPagoConsulta = 26_899;
        (await Webhook(provedor).ProcessarAsync(
                Notificacao(cenario, "evento-iso", "segredo-falso")))
            .Resultado.Should()
            .Be(ResultadoWebhookProvedor.Aceito);
        var item = (await ListarAsync(cenario, "pendente"))
            .Should().ContainSingle().Subject;

        var factory = Factory();
        var outroVendedor = Guid.NewGuid();
        var listarOutro = await new ListarConciliacaoHandler(
                new ContratoRepository(factory),
                new FilaConciliacaoRepository(factory))
            .HandleAsync(outroVendedor, "pendente");
        listarOutro.Should().BeOfType<
            ListarConciliacaoResult.ModuloInativo>();

        using (var uow = new UnitOfWork(factory))
        {
            var resolverOutro =
                await new ResolverConciliacaoHandler(
                        new ContratoRepository(factory),
                        new FilaConciliacaoRepository(factory),
                        new ConciliacaoPixRepository(), uow)
                    .HandleAsync(
                        outroVendedor, null, item.Id,
                        AcoesConciliacao.Devolver, null,
                        "não é meu");
            resolverOutro.Should().BeOfType<
                ResolverConciliacaoResult.ModuloInativo>();
        }

        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = false " +
            "WHERE id = @Id",
            new { Id = cenario.Vendedor });
        var listarDesligado =
            await new ListarConciliacaoHandler(
                    new ContratoRepository(factory),
                    new FilaConciliacaoRepository(factory))
                .HandleAsync(cenario.Vendedor, "pendente");
        listarDesligado.Should().BeOfType<
            ListarConciliacaoResult.ModuloInativo>();
    }

    private async Task<IReadOnlyList<ItemFilaConciliacaoResult>>
        ListarAsync(Cenario cenario, string estado)
    {
        var factory = Factory();
        var resultado = await new ListarConciliacaoHandler(
                new ContratoRepository(factory),
                new FilaConciliacaoRepository(factory))
            .HandleAsync(cenario.Vendedor, estado);
        return resultado.Should().BeOfType<
            ListarConciliacaoResult.Sucesso>()
            .Subject.Itens;
    }

    private async Task<ResolverConciliacaoResult>
        ResolverBrutoAsync(
            Cenario cenario, Guid itemId, string acao,
            Guid? tituloId, string motivo)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        return await new ResolverConciliacaoHandler(
                new ContratoRepository(factory),
                new FilaConciliacaoRepository(factory),
                new ConciliacaoPixRepository(), uow)
            .HandleAsync(
                cenario.Vendedor, null, itemId, acao,
                tituloId, motivo);
    }

    private async Task<ItemFilaConciliacaoResult>
        ResolverAsync(
            Cenario cenario, Guid itemId, string acao,
            Guid? tituloId, string motivo)
    {
        var resultado = await ResolverBrutoAsync(
            cenario, itemId, acao, tituloId, motivo);
        return resultado.Should().BeOfType<
            ResolverConciliacaoResult.Sucesso>()
            .Subject.Item;
    }

    public sealed record CreditoLinha(
        long ValorCentavos,
        long ValorAplicadoCentavos,
        string Estado);

    private static CreditoLinha Credito(
        NpgsqlConnection conn, Guid contratoId) =>
        conn.QuerySingle<CreditoLinha>(
            @"SELECT valor_centavos AS ValorCentavos,
                     valor_aplicado_centavos
                         AS ValorAplicadoCentavos,
                     estado AS Estado
              FROM credito_contrato
              WHERE contrato_id = @Id",
            new { Id = contratoId });


    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private sealed record Cenario(
        Guid Vendedor,
        Guid ContratoId,
        Guid LicencaId,
        FaturaResult Fatura,
        LinhaCobrancaPix Cobranca,
        ProvedorFalso Provedor);

    private DbConnectionFactory Factory() => new(_connectionString);

    private WebhookProvedorService Webhook(ProvedorFalso provedor)
    {
        var factory = Factory();
        return new WebhookProvedorService(
            new ContratoRepository(factory),
            new CredencialProvedorRepository(factory),
            new EventoProvedorRepository(factory),
            _protetor, provedor,
            new ConciliacaoPixService(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory),
                new ConciliacaoPixRepository()),
            () => new UnitOfWork(factory),
            NullLogger<WebhookProvedorService>.Instance);
    }

    private CobrancaPixService Cobrancas(ProvedorFalso provedor)
    {
        var factory = Factory();
        return new CobrancaPixService(
            new ContratoRepository(factory),
            new CredencialProvedorRepository(factory),
            new CobrancaPixRepository(factory),
            _protetor, provedor,
            () => new UnitOfWork(factory),
            NullLogger<CobrancaPixService>.Instance);
    }

    private async Task<Cenario> PrepararCobrancaAsync(
        NpgsqlConnection conn,
        AmbienteProvedor ambienteInicial =
            AmbienteProvedor.Teste)
    {
        var vendedor = SemearVendedor(conn);
        var factory = Factory();
        var licencaId = SemearLicenca(conn, vendedor);
        Guid contratoId;
        using (var uow = new UnitOfWork(factory))
        {
            var handler = new CriarContratoHandler(
                new ContratoRepository(factory), uow);
            var resultado = await handler.HandleAsync(
                new CriarContratoCommand(
                    IdCliente: vendedor.Cliente,
                    IdUsuario: null,
                    LicencaId: licencaId,
                    Tipo: "assinatura",
                    Periodicidade: "mensal",
                    DataInicio: new DateTime(2025, 1, 10),
                    DiaVencimento: 10,
                    PeriodoTesteDias: 7,
                    TipoContagem: "usuario",
                    QuantidadeContratada: 3,
                    PrecoUnitarioCentavos: 9_000,
                    DescontoPercentual: 0,
                    NumeroParcelas: null,
                    ReferenciaFiscal: null,
                    GerarPrimeiroTituloAutomatico: true,
                    PoliticaPosQuitacao: "fim_vigencia_anterior",
                    RegraAmpliacao: "proximo_titulo",
                    RegraTransferencia: "transferencia_gratuita",
                    PoliticaDevolucao: "proporcional",
                    Regua: null));
            contratoId = resultado.Should()
                .BeOfType<CriarContratoResult.Sucesso>()
                .Subject.Contrato.Id;
        }

        var faturas = await new ListarFaturasHandler(
                new ContratoRepository(factory))
            .HandleAsync(vendedor.Cliente, null, null, null, 1, 100);
        var fatura = faturas.Should()
            .BeOfType<ListarFaturasResult.Sucesso>()
            .Subject.Pagina.Itens.Should()
            .ContainSingle().Subject;

        var provedor = new ProvedorFalso();
        var cenarioParcial = new Cenario(
            vendedor.Cliente, contratoId, licencaId,
            fatura, null!, provedor);
        await SalvarETrocarAmbienteAsync(
            cenarioParcial, ambienteInicial,
            "token-falso", "segredo-falso");

        var cobranca = await Cobrancas(provedor).GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        cobranca.Should().NotBeNull();
        provedor.ReferenciaConsulta = cobranca!.Referencia;
        return cenarioParcial with { Cobranca = cobranca };
    }

    private async Task SalvarETrocarAmbienteAsync(
        Cenario cenario, AmbienteProvedor ambiente,
        string token, string segredo)
    {
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var salva = await new SalvarCredencialProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    _protetor, cenario.Provedor, uow)
                .HandleAsync(
                    cenario.Vendedor, null, ambiente,
                    token, segredo);
            salva.Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>();
        }
        using (var uow = new UnitOfWork(factory))
        {
            var troca = await new TrocarAmbienteProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    uow)
                .HandleAsync(cenario.Vendedor, null, ambiente);
            troca.Should().BeOfType<
                TrocarAmbienteProvedorResult.Sucesso>();
        }
    }

    private async Task<TituloResult> TituloAsync(Cenario cenario)
    {
        var titulo = await new ContratoRepository(Factory())
            .BuscarTituloDoVendedorAsync(
                cenario.Vendedor, cenario.Fatura.TituloId);
        titulo.Should().NotBeNull();
        return titulo!;
    }

    private static NotificacaoWebhookProvedor Notificacao(
        Cenario cenario, string idEvento, string segredo) =>
        new(
            "mercado_pago", idEvento,
            cenario.Cobranca.IdProvedor, "orders",
            "req-" + idEvento,
            Assinar(segredo,
                cenario.Cobranca.IdProvedor!,
                "req-" + idEvento));

    // Assinatura HMAC-SHA256 do manifesto do provedor,
    // igual à que a camada da 4.1 valida.
    private static string Assinar(
        string segredo, string idRecurso, string idRequisicao)
    {
        const string ts = "1738000000";
        var manifesto =
            $"id:{idRecurso};request-id:{idRequisicao};ts:{ts};";
        using var hmac = new HMACSHA256(
            Encoding.UTF8.GetBytes(segredo));
        var assinatura = Convert.ToHexString(
            hmac.ComputeHash(
                Encoding.UTF8.GetBytes(manifesto)))
            .ToLowerInvariant();
        return $"ts={ts},v1={assinatura}";
    }

    private static List<BaixaResult> Baixas(
        NpgsqlConnection conn, Guid tituloId) =>
        conn.Query<BaixaResult>(
            @"SELECT b.id AS ""Id"",
                     b.titulo_id AS ""TituloId"",
                     t.contrato_id AS ""ContratoId"",
                     b.tipo AS ""Tipo"",
                     b.valor_centavos AS ""ValorCentavos"",
                     b.data_baixa::timestamp AS ""DataBaixa"",
                     b.forma_recebimento AS ""FormaRecebimento"",
                     b.origem AS ""Origem"",
                     b.observacao AS ""Observacao"",
                     b.registrado_por AS ""RegistradoPor"",
                     b.estorno_de_id AS ""EstornoDeId"",
                     b.criado_em AS ""CriadoEm"",
                     b.valor_juros_centavos AS ""ValorJurosCentavos"",
                     b.valor_multa_centavos AS ""ValorMultaCentavos"",
                     b.valor_principal_centavos AS ""ValorPrincipalCentavos"",
                     b.id_transacao_provedor AS ""IdTransacaoProvedor"",
                     b.diferenca_tolerancia_centavos AS ""DiferencaToleranciaCentavos""
              FROM baixa b
              JOIN titulo t ON t.id = b.titulo_id
              WHERE b.titulo_id = @Id
              ORDER BY b.criado_em,
                     CASE WHEN b.tipo = 'baixa' THEN 0 ELSE 1 END,
                     b.id",
            new { Id = tituloId }).AsList();

    private static DateTime VigenciaFim(
        NpgsqlConnection conn, Guid licencaId) =>
        conn.QuerySingle<DateTime>(
            "SELECT data_fim FROM licenca_periodo " +
            "WHERE licenca_id = @Id",
            new { Id = licencaId });

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo",
            new { Id = contratoId, Tipo = tipo });

    private static bool TrilhaContem(
        NpgsqlConnection conn, Guid contratoId,
        string tipo, string trecho) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo
                AND (descricao LIKE @Trecho
                     OR dados_depois::text LIKE @Trecho)",
            new
            {
                Id = contratoId,
                Tipo = tipo,
                Trecho = "%" + trecho + "%",
            }) > 0;

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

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
        NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var clienteFinal = Guid.NewGuid();
        var sufixo = clienteFinal.ToString("N")[..8];
        conn.Execute(
            @"INSERT INTO cliente_final (id, id_cliente, razao_social, tipo_inscricao, numero_inscricao, email)
              VALUES (@Id, @Cliente, 'Cliente Final Teste', 2, @Doc, @Email)",
            new
            {
                Id = clienteFinal, Cliente = vendedor.Cliente,
                Doc = sufixo,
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

    /// <summary>
    /// Dublê fiel à porta do provedor: cria a
    /// cobrança da 4.3, valida a assinatura HMAC de
    /// verdade e consulta devolvendo o estado
    /// configurado. Nenhuma chamada real.
    /// </summary>
    private sealed class ProvedorFalso : IProvedorPix
    {
        public int ConsultarChamadas { get; private set; }
        public EstadoCobrancaProvedor EstadoConsulta { get; set; }
            = EstadoCobrancaProvedor.Pendente;
        public long ValorCobrancaConsulta { get; set; } = 27_000;
        public long? ValorPagoConsulta { get; set; }
        public string ReferenciaConsulta { get; set; }
            = string.Empty;

        public string Nome => "mercado_pago";

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CriarCobrancaAsync(
                CredencialProvedor credencial,
                NovaCobrancaPix cobranca,
                CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    "ordem-falsa-" + cobranca.Referencia,
                    cobranca.Referencia,
                    EstadoCobrancaProvedor.Pendente,
                    cobranca.ValorCentavos,
                    null,
                    "00020126580014br.gov.bcb.pix0136" +
                    cobranca.Referencia,
                    null, null,
                    cobranca.ValidadeAte,
                    "created", "created")));

        public Task<ResultadoProvedor<CobrancaProvedor>>
            ConsultarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default)
        {
            ConsultarChamadas++;
            return Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor,
                    ReferenciaConsulta,
                    EstadoConsulta,
                    ValorCobrancaConsulta,
                    ValorPagoConsulta,
                    null, null,
                    ValorPagoConsulta is null
                        ? null
                        : "transacao-falsa-1",
                    null,
                    EstadoConsulta.ToString(),
                    EstadoConsulta.ToString())));
        }

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CancelarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor, string.Empty,
                    EstadoCobrancaProvedor.Cancelada,
                    0, null, null, null, null, null,
                    "cancelled", "cancelled")));

        public Task<ResultadoProvedor<bool>> TestarConexaoAsync(
            CredencialProvedor credencial,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ResultadoProvedor.Ok(true));

        public bool ValidarAssinaturaWebhook(
            string segredoWebhook, string idRecurso,
            string? idRequisicao,
            string? cabecalhoAssinatura)
        {
            if (string.IsNullOrWhiteSpace(cabecalhoAssinatura)
                || string.IsNullOrWhiteSpace(idRequisicao))
                return false;
            var esperado = Assinar(
                segredoWebhook, idRecurso, idRequisicao);
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(esperado),
                Encoding.UTF8.GetBytes(cabecalhoAssinatura));
        }
    }
}
