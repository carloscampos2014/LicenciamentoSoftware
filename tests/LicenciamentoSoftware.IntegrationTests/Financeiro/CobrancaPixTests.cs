using Dapper;
using FluentAssertions;
using LicenciamentoSoftware.Application.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Abstractions;
using LicenciamentoSoftware.Application.Financeiro.Commands;
using LicenciamentoSoftware.Application.Financeiro.Handlers;
using LicenciamentoSoftware.Application.Financeiro.Results;
using LicenciamentoSoftware.Infrastructure.Persistence;
using LicenciamentoSoftware.Infrastructure.Persistence.Repositories;
using LicenciamentoSoftware.Infrastructure.Pdf;
using LicenciamentoSoftware.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LicenciamentoSoftware.IntegrationTests.Financeiro;

/// <summary>
/// Cobrança Pix ao gerar a fatura com PostgreSQL
/// real e provedor dublê — CI nunca chama o Mercado
/// Pago nem movimenta dinheiro (Fase 4, tarefa 4.3,
/// issue #298; decisões G1/G2/G7 fechadas em
/// 15/12/2026). Cobre T4.3.1 da spec:
///
///   fatura com QR e copia-e-cola válidos até o
///   vencimento no PDF; após o vencimento, PDF sem
///   QR pagável, com total atualizado e acerto
///   manual; título pago/cancelado/renegociado sem
///   QR pagável e substituta com Pix novo; falha do
///   provedor não bloqueia fatura/PDF e a nova
///   tentativa não duplica; sem credencial, fatura
///   sem Pix; isolamento, flag e ambiente.
///
/// Exemplo datado: mensal de 3 x R$ 90,00 =
/// R$ 270,00, primeiro título vencendo em
/// 10/01/2025 (data de início do contrato, D2),
/// multa de 2% e
/// juros de 1% ao mês. Datas passadas e
/// determinísticas; credenciais falsas e óbvias.
/// </summary>
[Trait("Category", "Integration")]
public class CobrancaPixTests : IDisposable
{
    private static readonly Guid TipoPeriodo =
        Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly string _connectionString;
    private readonly string _testDatabase;
    private readonly CredencialProvedorProtector _protetor =
        new(new EphemeralDataProtectionProvider());
    private bool _disposed;

    public CobrancaPixTests()
    {
        var baseConn = Environment.GetEnvironmentVariable(
                "ConnectionStrings__DefaultConnection")
            ?? throw new InvalidOperationException(
                "Variável ConnectionStrings__DefaultConnection não definida. " +
                "Configure antes de rodar testes de integração.");

        _testDatabase =
            $"licenciamento_cobranca_pix_{Guid.NewGuid():N}";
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

    // T4.3.1 — cobrança nasce com a fatura pelo valor
    // dela, válida até o fim do vencimento, QR e
    // copia-e-cola no PDF; rodar de novo não duplica;
    // PDF baixado depois do vencimento mostra o Pix
    // expirado, o total atualizado e o acerto manual,
    // sem QR pagável (G1).
    [Fact]
    public async Task T431_CriaComFatura_QrValidoAteVencimento_EExpiraDepois()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        fatura.ValorCentavos.Should().Be(27_000);
        fatura.Vencimento.Should().Be(new DateTime(2025, 1, 10));

        var provedor = new ProvedorFalso();
        await AtivarCredencialAsync(
            provedor, vendedor.Cliente, AmbienteProvedor.Teste);
        var servico = Servico(provedor);

        var linha = await servico.GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        linha.Should().NotBeNull();
        linha!.Estado.Should().Be("pendente");
        linha.Ambiente.Should().Be("teste");
        linha.ValorCentavos.Should().Be(27_000);
        linha.ValorPrincipalCentavos.Should().Be(27_000);
        linha.ValorMultaCentavos.Should().Be(0);
        linha.ValorJurosCentavos.Should().Be(0);
        linha.Referencia.Should().Be(
            CobrancaPixService.ReferenciaDe(fatura.TituloId));
        linha.Txid.Should().Be(linha.Referencia);
        linha.CopiaECola.Should().Contain(linha.Referencia);
        linha.IdProvedor.Should().NotBeNullOrWhiteSpace();
        // Fim de 10/01/2025 em America/Sao_Paulo =
        // 11/01 02:59:59 UTC.
        linha.ValidadeAte.Should().BeCloseTo(
            new DateTime(2025, 1, 11, 2, 59, 59, DateTimeKind.Utc),
            TimeSpan.FromSeconds(2));

        provedor.CriarChamadas.Should().Be(1);
        var pedido = provedor.UltimaCobranca!;
        pedido.ValorCentavos.Should().Be(27_000);
        pedido.Referencia.Should().Be(linha.Referencia);
        pedido.ChaveIdempotencia.Should().Be(linha.Referencia);
        pedido.EmailPagador.Should().Contain("@teste.local");
        pedido.ValidadeAte.Date.Should().Be(new DateTime(2025, 1, 10));
        pedido.ValidadeAte.Offset.Should().Be(TimeSpan.FromHours(-3));
        provedor.UltimaCredencial!.AccessToken
            .Should().Be("token-falso-teste");
        provedor.UltimaCredencial.Ambiente
            .Should().Be(AmbienteProvedor.Teste);

        // Repetir não duplica: nem chamada, nem linha,
        // nem trilha.
        var deNovo = await servico.GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 6),
            atorUsuarioId: null, origemAutomatica: true);
        deNovo!.Id.Should().Be(linha.Id);
        provedor.CriarChamadas.Should().Be(1);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM cobranca_pix WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(1);
        EventosTrilha(conn, contrato.Id, "cobranca_pix_criada")
            .Should().Be(1);

        // A fatura expõe o estado do Pix, sem copia-e-cola.
        var comPix = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        comPix.PixEstado.Should().Be("pendente");
        comPix.PixAmbiente.Should().Be("teste");
        comPix.PixValorCentavos.Should().Be(27_000);
        comPix.PixUltimoErro.Should().BeNull();

        // PDF antes do vencimento: QR desenhado e
        // copia-e-cola pagável.
        var documento = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, fatura.Id,
                new DateTime(2025, 1, 5, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        documento.TemQrCodePix.Should().BeTrue();
        var textos = documento.Linhas.Select(l => l.Texto).ToList();
        textos.Should().Contain(linha.CopiaECola);
        textos.Should().Contain("Valor do Pix: R$ 270,00");
        textos.Should().Contain(l =>
            l.Contains(
                "Pix válido até o fim de 10/01/2025",
                StringComparison.Ordinal));
        textos.Should().Contain(l =>
            l.Contains(
                "Ambiente de teste do provedor",
                StringComparison.Ordinal));
        provedor.CriarChamadas.Should().Be(1);

        // PDF depois do vencimento: expirado, total
        // atualizado (270,00 + multa 5,40 + juros de
        // 2 dias 0,18) e acerto manual — sem QR nem
        // copia-e-cola pagável (G1).
        var expirado = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, fatura.Id,
                new DateTime(2025, 1, 12, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        expirado.TemQrCodePix.Should().BeFalse();
        var textosExpirado =
            expirado.Linhas.Select(l => l.Texto).ToList();
        textosExpirado.Should().NotContain(linha.CopiaECola);
        textosExpirado.Should().Contain(l =>
            l.Contains(
                "Pix expirado no vencimento (10/01/2025)",
                StringComparison.Ordinal));
        textosExpirado.Should().Contain(l =>
            l.Contains(
                "Total atualizado com encargos em " +
                "12/01/2025: R$ 275,58",
                StringComparison.Ordinal));
        textosExpirado.Should().Contain(l =>
            l.Contains(
                "Acerto manual com o emissor",
                StringComparison.Ordinal));

        var linhaExpirada = await servico.GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 12),
            atorUsuarioId: null, origemAutomatica: true);
        linhaExpirada!.Estado.Should().Be("expirada");
        EventosTrilha(conn, contrato.Id, "cobranca_pix_expirada")
            .Should().Be(1);
        // Sem reemissão: provedor não é chamado de novo.
        provedor.CriarChamadas.Should().Be(1);
    }

    // G2 — provedor fora do ar: fatura e PDF saem sem
    // Pix, a falha fica registrada e visível, e a
    // nova tentativa conclui na mesma linha, sem
    // duplicar. Sem credencial ativa, nada é tentado.
    [Fact]
    public async Task FalhaProvedor_NaoBloqueia_RetentaSemDuplicar_SemCredencialSemPix()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var contrato = await CriarContratoMensalAsync(conn, vendedor);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;

        var provedor = new ProvedorFalso { FalharCriacao = true };
        await AtivarCredencialAsync(
            provedor, vendedor.Cliente, AmbienteProvedor.Teste);
        var servico = Servico(provedor);

        var falhou = await servico.GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        falhou.Should().NotBeNull();
        falhou!.Estado.Should().Be("pendente");
        falhou.CopiaECola.Should().BeNull();
        falhou.UltimoErroTipo.Should().Be("ProvedorIndisponivel");
        falhou.UltimoErroMensagem.Should().Contain("fora do ar");
        falhou.Tentativas.Should().Be(1);
        EventosTrilha(conn, contrato.Id, "cobranca_pix_falha")
            .Should().Be(1);

        // PDF sai sem Pix e sem travar; a falha aparece
        // na fatura para o vendedor ver.
        var documento = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, fatura.Id,
                new DateTime(2025, 1, 5, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        documento.TemQrCodePix.Should().BeFalse();
        documento.Linhas.Select(l => l.Texto).Should().Contain(l =>
            l.Contains(
                "Pix: não disponível nesta fatura",
                StringComparison.Ordinal));
        var comFalha = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        comFalha.PixEstado.Should().Be("pendente");
        comFalha.PixUltimoErro.Should().Contain("fora do ar");

        // Provedor volta: a nova tentativa conclui na
        // mesma linha, sem duplicar cobrança.
        provedor.FalharCriacao = false;
        var concluiu = await servico.GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 6),
            atorUsuarioId: null, origemAutomatica: true);
        concluiu!.Id.Should().Be(falhou.Id);
        concluiu.CopiaECola.Should().NotBeNullOrWhiteSpace();
        concluiu.UltimoErroMensagem.Should().BeNull();
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM cobranca_pix WHERE id_cliente = @Id",
            new { Id = vendedor.Cliente }).Should().Be(1);
        EventosTrilha(conn, contrato.Id, "cobranca_pix_criada")
            .Should().Be(1);

        // Sem credencial ativa: nenhuma linha, nenhuma
        // chamada, fatura sem Pix (G2).
        var semCredencial = SemearVendedor(conn, moduloAtivo: true);
        await CriarContratoMensalAsync(conn, semCredencial);
        var faturaSem = (await FaturasAsync(semCredencial.Cliente))
            .Should().ContainSingle().Subject;
        var chamadasAntes = provedor.CriarChamadas;
        var nada = await servico.GarantirAsync(
            semCredencial.Cliente, faturaSem,
            new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        nada.Should().BeNull();
        provedor.CriarChamadas.Should().Be(chamadasAntes);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM cobranca_pix WHERE id_cliente = @Id",
            new { Id = semCredencial.Cliente }).Should().Be(0);
        faturaSem.PixEstado.Should().BeNull();
    }

    // G1 — título pago cancela a cobrança no provedor
    // e o PDF novo não mostra QR pagável; renegociado
    // cancela a original e a substituta nasce com Pix
    // novo até o vencimento dela; contrato cancelado
    // também encerra sem QR.
    [Fact]
    public async Task PagoRenegociadoCancelado_SemQrPagavel_SubstitutaComPixNovo()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var provedor = new ProvedorFalso();
        await AtivarCredencialAsync(
            provedor, vendedor.Cliente, AmbienteProvedor.Teste);
        var servico = Servico(provedor);

        // Pago: quitação cancela a cobrança.
        var contratoPago = await CriarContratoMensalAsync(conn, vendedor);
        var faturaPaga = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == contratoPago.Id);
        var linhaPaga = await servico.GarantirAsync(
            vendedor.Cliente, faturaPaga, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        linhaPaga!.CopiaECola.Should().NotBeNullOrWhiteSpace();
        await BaixarTituloAsync(
            provedor, vendedor.Cliente, faturaPaga.TituloId,
            27_000, new DateTime(2025, 1, 6));
        provedor.CancelarChamadas.Should().Be(1);
        var cancelada = await servico.GarantirAsync(
            vendedor.Cliente, faturaPaga, new DateTime(2025, 1, 7),
            atorUsuarioId: null, origemAutomatica: true);
        cancelada!.Estado.Should().Be("cancelada");
        EventosTrilha(conn, contratoPago.Id, "cobranca_pix_cancelada")
            .Should().Be(1);
        var pdfPago = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, faturaPaga.Id,
                new DateTime(2025, 1, 7, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        pdfPago.TemQrCodePix.Should().BeFalse();
        pdfPago.Linhas.Select(l => l.Texto)
            .Should().NotContain(linhaPaga.CopiaECola);

        // Renegociado: original cancela, substituta
        // nasce com Pix novo válido até 10/03/2025.
        var contratoAcordo =
            await CriarContratoMensalAsync(conn, vendedor);
        var faturaOriginal = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == contratoAcordo.Id);
        var linhaOriginal = await servico.GarantirAsync(
            vendedor.Cliente, faturaOriginal,
            new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        linhaOriginal!.CopiaECola.Should().NotBeNullOrWhiteSpace();
        await RenegociarAsync(
            provedor, vendedor.Cliente, faturaOriginal.TituloId,
            new DateTime(2025, 3, 10), new DateTime(2025, 1, 5));

        var faturasAcordo = (await FaturasAsync(vendedor.Cliente))
            .Where(f => f.ContratoId == contratoAcordo.Id).ToList();
        var original = faturasAcordo.Single(
            f => f.Id == faturaOriginal.Id);
        var substituta = faturasAcordo.Single(
            f => f.Id != faturaOriginal.Id);
        original.PixEstado.Should().Be("cancelada");
        substituta.Vencimento.Should().Be(new DateTime(2025, 3, 10));
        substituta.PixEstado.Should().Be("pendente");
        substituta.PixValorCentavos.Should().Be(27_000);

        var pdfOriginal = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, original.Id,
                new DateTime(2025, 2, 1, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        pdfOriginal.TemQrCodePix.Should().BeFalse();
        pdfOriginal.Linhas.Select(l => l.Texto)
            .Should().NotContain(linhaOriginal.CopiaECola);

        var pdfSubstituta = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, substituta.Id,
                new DateTime(2025, 2, 1, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        pdfSubstituta.TemQrCodePix.Should().BeTrue();
        pdfSubstituta.Linhas.Select(l => l.Texto).Should().Contain(l =>
            l.Contains(
                "Pix válido até o fim de 10/03/2025",
                StringComparison.Ordinal));

        // Cancelado: sincronização encerra sem QR.
        var contratoCancelado =
            await CriarContratoMensalAsync(conn, vendedor);
        var faturaCancelada = (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.ContratoId == contratoCancelado.Id);
        var linhaCancelada = await servico.GarantirAsync(
            vendedor.Cliente, faturaCancelada,
            new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        linhaCancelada!.CopiaECola.Should().NotBeNullOrWhiteSpace();
        conn.Execute(
            "UPDATE contrato SET status = 'cancelado' WHERE id = @Id",
            new { Id = contratoCancelado.Id });
        var faturaCanceladaAtual =
            (await FaturasAsync(vendedor.Cliente))
            .Single(f => f.Id == faturaCancelada.Id);
        faturaCanceladaAtual.Status.Should().Be("cancelada");
        var sincronizada = await servico.GarantirAsync(
            vendedor.Cliente, faturaCanceladaAtual,
            new DateTime(2025, 1, 6),
            atorUsuarioId: null, origemAutomatica: true);
        sincronizada!.Estado.Should().Be("cancelada");
        var pdfCancelada = (await BaixarPdfAsync(
                provedor, vendedor.Cliente, faturaCancelada.Id,
                new DateTime(2025, 1, 6, 15, 0, 0, DateTimeKind.Utc)))
            .Should().BeOfType<BaixarFaturaPdfResult.Sucesso>()
            .Subject.Documento;
        pdfCancelada.TemQrCodePix.Should().BeFalse();
        pdfCancelada.Linhas.Select(l => l.Texto)
            .Should().NotContain(linhaCancelada.CopiaECola);
    }

    // Job diário cria o que falta e não repete;
    // aviso leva o Pix no corpo e no PDF; isolamento
    // entre vendedores, flag desligada e ambiente de
    // produção gravado na cobrança (G7).
    [Fact]
    public async Task JobEAviso_IsolamentoFlagEAmbiente()
    {
        using var conn = Abrir();
        var vendedor = SemearVendedor(conn, moduloAtivo: true);
        var outro = SemearVendedor(conn, moduloAtivo: true);
        await CriarContratoMensalAsync(conn, vendedor);
        await CriarContratoMensalAsync(conn, outro);
        var fatura = (await FaturasAsync(vendedor.Cliente))
            .Should().ContainSingle().Subject;
        var faturaOutro = (await FaturasAsync(outro.Cliente))
            .Should().ContainSingle().Subject;

        var provedor = new ProvedorFalso();
        await AtivarCredencialAsync(
            provedor, vendedor.Cliente, AmbienteProvedor.Producao);
        var servico = Servico(provedor);

        // Isolamento: garantir a fatura do outro com o
        // vendedor errado não cria nada nem chama o
        // provedor com a credencial dele.
        var invasao = await servico.GarantirAsync(
            vendedor.Cliente, faturaOutro,
            new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        invasao.Should().BeNull();
        provedor.CriarChamadas.Should().Be(0);
        conn.QuerySingle<int>(
            "SELECT COUNT(*) FROM cobranca_pix WHERE id_cliente = @Id",
            new { Id = outro.Cliente }).Should().Be(0);

        // Job: cria a do vendedor com credencial, no
        // ambiente de produção; rodar de novo é no-op.
        var rodada = await servico.ExecutarAsync(
            new DateTime(2025, 1, 5));
        rodada.Candidatas.Should().Be(1);
        rodada.Concluidas.Should().Be(1);
        rodada.Falhas.Should().Be(0);
        var linha = await servico.GarantirAsync(
            vendedor.Cliente, fatura, new DateTime(2025, 1, 5),
            atorUsuarioId: null, origemAutomatica: true);
        linha!.Ambiente.Should().Be("producao");
        linha.CopiaECola.Should().NotBeNullOrWhiteSpace();
        provedor.UltimaCredencial!.Ambiente
            .Should().Be(AmbienteProvedor.Producao);

        var segunda = await servico.ExecutarAsync(
            new DateTime(2025, 1, 5));
        segunda.Candidatas.Should().Be(0);
        provedor.CriarChamadas.Should().Be(1);

        // Aviso de antes do vencimento anuncia o Pix e
        // anexa o PDF com QR. O outro vendedor sai da
        // varredura para o aviso ser só o deste.
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = FALSE WHERE id = @Id",
            new { Id = outro.Cliente });
        var email = new EmailFalso();
        var avisos = await RodarAvisosAsync(
            provedor, email, new DateTime(2025, 1, 5));
        avisos.Enviados.Should().Be(1);
        var enviado = email.Enviados.Should().ContainSingle().Subject;
        enviado.CorpoHtml.Should().Contain(
            "Pagamento por Pix: o QR Code e o copia e cola " +
            "estão no PDF anexado");

        // Flag desligada: nada é tentado de novo e a
        // cobrança existente não vaza para o outro.
        conn.Execute(
            "UPDATE cliente SET modulo_financeiro_ativo = FALSE WHERE id = @Id",
            new { Id = vendedor.Cliente });
        var rodadaFlag = await servico.ExecutarAsync(
            new DateTime(2025, 1, 6));
        rodadaFlag.Candidatas.Should().Be(0);
        var pdfFlag = await BaixarPdfAsync(
            provedor, vendedor.Cliente, fatura.Id,
            new DateTime(2025, 1, 6, 15, 0, 0, DateTimeKind.Utc));
        pdfFlag.Should().BeOfType<BaixarFaturaPdfResult.NaoEncontrada>();
    }

    // V027: tabela, unicidades e tipos de trilha da
    // cobrança; nenhum dado de credencial na tabela.
    [Fact]
    public void V027_TabelaUnicidadesETrilha()
    {
        using var conn = Abrir();
        var colunas = conn.Query<string>(
            @"SELECT column_name FROM information_schema.columns
              WHERE table_name = 'cobranca_pix'").ToList();
        colunas.Should().Contain(
            ["referencia", "txid", "id_provedor", "copia_e_cola",
             "validade_ate", "estado", "ambiente",
             "valor_principal_centavos", "valor_multa_centavos",
             "valor_juros_centavos"]);
        colunas.Should().NotContain(c =>
            c.Contains("token", StringComparison.Ordinal)
            || c.Contains("segredo", StringComparison.Ordinal)
            || c.Contains("credencial", StringComparison.Ordinal));

        var definicao = conn.QuerySingle<string>(
            @"SELECT pg_get_constraintdef(oid)
              FROM pg_constraint
              WHERE conname = 'evento_trilha_tipo_evento_check'");
        definicao.Should().Contain("cobranca_pix_criada");
        definicao.Should().Contain("cobranca_pix_cancelada");
        definicao.Should().Contain("cobranca_pix_expirada");
        definicao.Should().Contain("cobranca_pix_falha");
        definicao.Should().Contain("credencial_provedor_cadastrada");
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private DbConnectionFactory Factory() => new(_connectionString);

    private CobrancaPixService Servico(ProvedorFalso provedor)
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

    private async Task AtivarCredencialAsync(
        ProvedorFalso provedor, Guid vendedor,
        AmbienteProvedor ambiente)
    {
        var factory = Factory();
        using (var uow = new UnitOfWork(factory))
        {
            var salva = await new SalvarCredencialProvedorHandler(
                    new ContratoRepository(factory),
                    new CredencialProvedorRepository(factory),
                    _protetor, provedor, uow)
                .HandleAsync(
                    vendedor, null, ambiente,
                    ambiente == AmbienteProvedor.Producao
                        ? "token-falso-producao"
                        : "token-falso-teste",
                    "segredo-falso");
            salva.Should().BeOfType<
                SalvarCredencialProvedorResult.Sucesso>();
        }
        using var uowTroca = new UnitOfWork(factory);
        var troca = await new TrocarAmbienteProvedorHandler(
                new ContratoRepository(factory),
                new CredencialProvedorRepository(factory),
                uowTroca)
            .HandleAsync(vendedor, null, ambiente);
        troca.Should().BeOfType<TrocarAmbienteProvedorResult.Sucesso>();
    }

    private async Task<IReadOnlyList<FaturaResult>> FaturasAsync(
        Guid vendedor)
    {
        var resultado = await new ListarFaturasHandler(
                new ContratoRepository(Factory()))
            .HandleAsync(vendedor, null, null, null, 1, 100);
        return resultado.Should()
            .BeOfType<ListarFaturasResult.Sucesso>()
            .Subject.Pagina.Itens;
    }

    private async Task<BaixarFaturaPdfResult> BaixarPdfAsync(
        ProvedorFalso provedor, Guid vendedor, Guid faturaId,
        DateTime utcNow)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new BaixarFaturaPdfHandler(
            new ContratoRepository(factory), uow,
            new PdfSharpFaturaPdfGerador(),
            new RelogioFalso(utcNow),
            Servico(provedor));
        return await handler.HandleAsync(vendedor, null, faturaId);
    }

    private async Task BaixarTituloAsync(
        ProvedorFalso provedor, Guid vendedor, Guid tituloId,
        long valorCentavos, DateTime dataBaixa)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new RegistrarBaixaHandler(
            new ContratoRepository(factory), uow,
            Servico(provedor));
        var resultado = await handler.HandleAsync(
            new RegistrarBaixaCommand(
                vendedor, null, tituloId, dataBaixa,
                valorCentavos, "pix_manual", null));
        resultado.Should()
            .BeOfType<RegistrarBaixaResult.Sucesso>();
    }

    private async Task RenegociarAsync(
        ProvedorFalso provedor, Guid vendedor, Guid tituloId,
        DateTime vencimento, DateTime referencia)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new RenegociarTituloHandler(
            new ContratoRepository(factory), uow,
            Servico(provedor));
        var resultado = await handler.HandleAsync(
            new RenegociarTituloCommand(
                vendedor, null, tituloId, "reagendar",
                vencimento, null, 0, null),
            referencia);
        resultado.Should()
            .BeOfType<RenegociarTituloResult.Sucesso>();
    }

    private async Task<AvisosCobrancaResultado> RodarAvisosAsync(
        ProvedorFalso provedor, EmailFalso email,
        DateTime dataReferencia)
    {
        var factory = Factory();
        var servico = new AvisosCobrancaService(
            new ContratoRepository(factory),
            email,
            new PdfSharpFaturaPdfGerador(),
            () => new UnitOfWork(factory),
            NullLogger<AvisosCobrancaService>.Instance,
            cobrancasPix: Servico(provedor));
        return await servico.ExecutarAsync(dataReferencia);
    }

    private async Task<ContratoDetalheResult>
        CriarContratoMensalAsync(
            NpgsqlConnection conn, VendedorSemeado vendedor)
    {
        var factory = Factory();
        using var uow = new UnitOfWork(factory);
        var handler = new CriarContratoHandler(
            new ContratoRepository(factory), uow);
        var resultado = await handler.HandleAsync(new CriarContratoCommand(
            IdCliente: vendedor.Cliente,
            IdUsuario: null,
            LicencaId: SemearLicenca(conn, vendedor),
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
        return resultado.Should()
            .BeOfType<CriarContratoResult.Sucesso>()
            .Subject.Contrato;
    }

    private static int EventosTrilha(
        NpgsqlConnection conn, Guid contratoId, string tipo) =>
        conn.QuerySingle<int>(
            @"SELECT COUNT(*) FROM evento_trilha
              WHERE contrato_id = @Id AND tipo_evento = @Tipo",
            new { Id = contratoId, Tipo = tipo });

    private sealed record VendedorSemeado(
        Guid Cliente, Guid ClienteFinal, Guid Aplicacao);

    private static VendedorSemeado SemearVendedor(
        NpgsqlConnection conn, bool moduloAtivo)
    {
        var cliente = Guid.NewGuid();
        var clienteFinal = Guid.NewGuid();
        var aplicacao = Guid.NewGuid();
        var sufixo = cliente.ToString("N")[..8];

        conn.Execute(
            @"INSERT INTO cliente (id, razao_social, tipo_inscricao, numero_inscricao, email, modulo_financeiro_ativo)
              VALUES (@Id, 'Vendedor Teste', 2, @Doc, @Email, @Ativo)",
            new
            {
                Id = cliente,
                Doc = sufixo,
                Email = $"vendedor{sufixo}@teste.local",
                Ativo = moduloAtivo,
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

    private sealed class RelogioFalso(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }

    private sealed class EmailFalso : IEmailService
    {
        public List<EmailCobranca> Enviados { get; } = [];

        public Task EnviarAsync(
            string destinatario, string assunto, string corpoHtml,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException(
                "Cobrança usa EnviarCobrancaAsync.");

        public Task EnviarCobrancaAsync(
            EmailCobranca email,
            CancellationToken cancellationToken = default)
        {
            Enviados.Add(email);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Dublê fiel à porta do provedor: cria com
    /// copia-e-cola determinístico pela referência,
    /// cancela e testa conexão; falha de criação é
    /// ligável para provar o G2. Nenhuma chamada real.
    /// </summary>
    private sealed class ProvedorFalso : IProvedorPix
    {
        public bool FalharCriacao { get; set; }
        public int CriarChamadas { get; private set; }
        public int CancelarChamadas { get; private set; }
        public NovaCobrancaPix? UltimaCobranca { get; private set; }
        public CredencialProvedor? UltimaCredencial { get; private set; }

        public string Nome => "mercado_pago";

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CriarCobrancaAsync(
                CredencialProvedor credencial,
                NovaCobrancaPix cobranca,
                CancellationToken cancellationToken = default)
        {
            CriarChamadas++;
            UltimaCredencial = credencial;
            UltimaCobranca = cobranca;
            if (FalharCriacao)
            {
                return Task.FromResult(
                    ResultadoProvedor.Falha<CobrancaProvedor>(
                        new ErroProvedor(
                            TipoErroProvedor.ProvedorIndisponivel,
                            "Provedor fora do ar (teste).",
                            503, null)));
            }
            var copiaECola =
                "00020126580014br.gov.bcb.pix0136" +
                cobranca.Referencia +
                "5204000053039865406270.005802BR" +
                "5913VENDEDOR TESTE6009SAO PAULO" +
                "62070503***6304ABCD";
            return Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    "ordem-falsa-" + cobranca.Referencia,
                    cobranca.Referencia,
                    EstadoCobrancaProvedor.Pendente,
                    cobranca.ValorCentavos,
                    null,
                    copiaECola,
                    null,
                    null,
                    cobranca.ValidadeAte,
                    "created",
                    "created")));
        }

        public Task<ResultadoProvedor<CobrancaProvedor>>
            ConsultarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default) =>
            throw new NotSupportedException(
                "Consulta é a tarefa 4.4/4.6.");

        public Task<ResultadoProvedor<CobrancaProvedor>>
            CancelarCobrancaAsync(
                CredencialProvedor credencial,
                string idProvedor,
                CancellationToken cancellationToken = default)
        {
            CancelarChamadas++;
            UltimaCredencial = credencial;
            return Task.FromResult(ResultadoProvedor.Ok(
                new CobrancaProvedor(
                    idProvedor,
                    string.Empty,
                    EstadoCobrancaProvedor.Cancelada,
                    0, null, null, null, null, null,
                    "cancelled", "cancelled")));
        }

        public Task<ResultadoProvedor<bool>> TestarConexaoAsync(
            CredencialProvedor credencial,
            CancellationToken cancellationToken = default)
        {
            UltimaCredencial = credencial;
            return Task.FromResult(ResultadoProvedor.Ok(true));
        }

        public bool ValidarAssinaturaWebhook(
            string segredoWebhook, string idRecurso,
            string? idRequisicao,
            string? cabecalhoAssinatura) =>
            throw new NotSupportedException(
                "Webhook é a tarefa 4.4.");
    }
}
