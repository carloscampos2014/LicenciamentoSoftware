using Dapper;
using LicenciamentoSoftware.Application.Licenca.Abstractions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Infrastructure.Persistence.Repositories;

/// <summary>
/// Repositório de leitura enriquecida para o fluxo de validação de licença.
/// Consolida licença + tipo + detalhe em uma única roundtrip ao banco.
/// </summary>
public sealed class ValidacaoLicencaRepository : IValidacaoLicencaRepository
{
    private readonly DbConnectionFactory _factory;

    public ValidacaoLicencaRepository(DbConnectionFactory factory) => _factory = factory;

    public async Task<LicencaValidacaoInfo?> BuscarParaValidacaoAsync(
        Guid idLicenca, CancellationToken ct = default)
    {
        // Query única que traz todos os campos necessários para a decisão de validação.
        // LEFT JOIN nos três tipos de detalhe — apenas um deles será não-nulo por licença.
        const string sql = """
            SELECT
                l.id                          AS "Id",
                l.id_cliente                  AS "IdCliente",
                l.ativo                       AS "Ativo",
                a.id_tipo_licenca             AS "IdTipoLicenca",
                -- Por Período
                lp.data_fim                   AS "DataFim",
                lp.renovacao_automatica       AS "RenovacaoAutomatica",
                -- Por Usuários
                lu.quantidade_maxima          AS "QuantidadeMaximaUsuarios",
                lu.max_sessoes_por_usuario    AS "MaxSessoesPorUsuario",
                lu.tempo_limite_sessao_horas  AS "TempoLimiteSessaoHoras",
                -- Por Instalação
                li.quantidade_maxima          AS "QuantidadeMaximaInstalacoes",
                -- Módulo financeiro (Fase 0, tarefa 0.7): flag do vendedor
                -- e suspensão pela régua do contrato ativo da licença.
                -- Com a flag desligada, a suspensão é sempre false e a
                -- validação é idêntica à anterior ao módulo (T0.7.2).
                -- Saldo em aberto é o de PRINCIPAL (tarefa 2.2,
                -- decisão E3): pagar só encargos não quita o título
                -- nem reverte a suspensão.
                c.modulo_financeiro_ativo     AS "ModuloFinanceiroAtivo",
                (c.modulo_financeiro_ativo AND EXISTS (
                    SELECT 1
                    FROM contrato ct
                    JOIN titulo t ON t.contrato_id = ct.id
                    WHERE ct.licenca_id = l.id
                      AND ct.status = 'ativo'
                      AND ct.modo_aplicacao_estagios = 'automatico'
                      AND t.status IN ('aberto', 'vencido')
                      AND (SELECT COALESCE(SUM(COALESCE(
                               CASE WHEN b.tipo = 'estorno'
                                    THEN -b.valor_principal_centavos
                                    ELSE b.valor_principal_centavos END,
                               b.valor_centavos)), 0)
                           FROM baixa b WHERE b.titulo_id = t.id) < t.valor_centavos
                      AND CURRENT_DATE - t.vencimento >= COALESCE((
                            SELECT cr.dias_ate_suspensao
                            FROM configuracao_regua cr
                            WHERE cr.vigencia_inicio <= CURRENT_DATE
                              AND (cr.vigencia_fim IS NULL OR cr.vigencia_fim >= CURRENT_DATE)
                              AND (cr.contrato_id = ct.id
                                OR (cr.contrato_id IS NULL
                                    AND cr.id_cliente = ct.id_cliente
                                    AND cr.periodicidade = ct.periodicidade)
                                OR (cr.contrato_id IS NULL
                                    AND cr.id_cliente IS NULL
                                    AND cr.periodicidade = ct.periodicidade))
                            ORDER BY (cr.contrato_id IS NOT NULL) DESC,
                                     (cr.id_cliente IS NOT NULL) DESC,
                                     cr.vigencia_inicio DESC,
                                     cr.criado_em DESC
                            LIMIT 1), 2147483647)
                ))                            AS "LicencaSuspensaFinanceiro"
            FROM licenca l
            JOIN cliente c ON c.id = l.id_cliente
            JOIN aplicacao a ON a.id = l.id_aplicativo
            LEFT JOIN licenca_periodo     lp ON lp.licenca_id = l.id
            LEFT JOIN licenca_usuarios    lu ON lu.licenca_id = l.id
            LEFT JOIN licenca_instalacao  li ON li.licenca_id = l.id
            WHERE l.id = @IdLicenca
            LIMIT 1
            """;

        using var conn = _factory.CreateConnection();
        return await conn.QueryFirstOrDefaultAsync<LicencaValidacaoInfo>(
            new CommandDefinition(sql, new { IdLicenca = idLicenca }, cancellationToken: ct));
    }

    // Saldo de principal abatido de um título (decisão E3,
    // tarefa 2.2): juros/multa abatidos não abatem principal.
    // Fragmento sempre concatenado com separador explícito
    // (lição da PR #313).
    private const string SqlPrincipalAbatido = """
        COALESCE((SELECT SUM(COALESCE(
            CASE WHEN b.tipo = 'estorno'
                 THEN -b.valor_principal_centavos
                 ELSE b.valor_principal_centavos END,
            b.valor_centavos))
            FROM baixa b WHERE b.titulo_id = t.id), 0)
        """;

    /// <summary>
    /// Dados da régua do contrato financeiro da licença
    /// (tarefa 2.3, decisão E6): um contrato por licença para
    /// sempre (decisão D1), prazos resolvidos contrato, depois
    /// vendedor, depois global — a mesma resolução da
    /// suspensão desde a tarefa 0.7 — e títulos abertos com
    /// saldo de principal. Sem contrato, ou sem prazos
    /// legíveis, devolve null e a validação responde como
    /// antes do módulo.
    /// </summary>
    public async Task<DadosReguaValidacao?> BuscarReguaFinanceiraAsync(
        Guid idLicenca, CancellationToken ct = default)
    {
        const string sqlContrato = """
            SELECT ct.id                       AS "ContratoId",
                   ct.status                   AS "StatusContrato",
                   ct.quantidade_contratada    AS "QuantidadeContratada",
                   cr.dias_carencia            AS "DiasCarencia",
                   cr.dias_ate_restrito        AS "DiasAteRestrito",
                   cr.dias_ate_suspensao       AS "DiasAteSuspensao",
                   cr.prazo_x_dias             AS "PrazoXDias",
                   cr.dias_ate_cancelamento    AS "DiasAteCancelamento",
                   ct.modo_aplicacao_estagios   AS "ModoAplicacaoEstagios",
                   ct.adiar_efeito_fim_semana   AS "AdiarEfeitoFimSemana",
                   ce.estagio                   AS "EstagioConfirmado"
            FROM contrato ct
            LEFT JOIN LATERAL (
                SELECT estagio FROM confirmacao_estagio
                WHERE contrato_id = ct.id AND encerrado_em IS NULL
                ORDER BY confirmado_em DESC
                LIMIT 1
            ) ce ON TRUE
            LEFT JOIN LATERAL (
                SELECT dias_carencia, dias_ate_restrito,
                       dias_ate_suspensao, prazo_x_dias,
                       dias_ate_cancelamento
                FROM configuracao_regua
                WHERE vigencia_inicio <= CURRENT_DATE
                  AND (vigencia_fim IS NULL OR vigencia_fim >= CURRENT_DATE)
                  AND (contrato_id = ct.id
                    OR (contrato_id IS NULL
                        AND id_cliente = ct.id_cliente
                        AND periodicidade = ct.periodicidade)
                    OR (contrato_id IS NULL
                        AND id_cliente IS NULL
                        AND periodicidade = ct.periodicidade))
                ORDER BY (contrato_id IS NOT NULL) DESC,
                         (id_cliente IS NOT NULL) DESC,
                         vigencia_inicio DESC,
                         criado_em DESC
                LIMIT 1
            ) cr ON TRUE
            WHERE ct.licenca_id = @IdLicenca
            LIMIT 1
            """;
        var sqlTitulos = """
            SELECT t.id              AS "Id",
                   t.numero          AS "Numero",
                   t.vencimento::timestamp AS "Vencimento",
                   (t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                   )::bigint         AS "SaldoCentavos",
                   t.status          AS "Status"
            FROM titulo t
            WHERE t.contrato_id = @ContratoId
              AND t.status = 'aberto'
              AND t.valor_centavos -
            """ + "\n" + SqlPrincipalAbatido + "\n" + """
                  > 0
            ORDER BY t.vencimento, t.numero
            """;

        using var conn = _factory.CreateConnection();
        var linha = await conn.QueryFirstOrDefaultAsync<LinhaReguaValidacao>(
            new CommandDefinition(sqlContrato,
                new { IdLicenca = idLicenca }, cancellationToken: ct));
        if (linha is null
            || linha.DiasCarencia is null
            || linha.DiasAteRestrito is null
            || linha.DiasAteSuspensao is null
            || linha.PrazoXDias is null
            || linha.DiasAteCancelamento is null)
        {
            return null;
        }

        var titulos = (await conn.QueryAsync<TituloAbertoRegua>(
            new CommandDefinition(sqlTitulos,
                new { linha.ContratoId }, cancellationToken: ct))).AsList();

        return new DadosReguaValidacao(
            linha.StatusContrato,
            linha.QuantidadeContratada,
            linha.DiasCarencia.Value,
            linha.DiasAteRestrito.Value,
            linha.DiasAteSuspensao.Value,
            linha.PrazoXDias.Value,
            linha.DiasAteCancelamento.Value,
            titulos,
            linha.ModoAplicacaoEstagios,
            linha.AdiarEfeitoFimSemana,
            linha.EstagioConfirmado);
    }

    // Público porque o Dapper materializa por reflexão de outro
    // assembly — tipo privado aninhado não é acessível a ele.
    // Prazos anuláveis: sem régua legível o método devolve
    // null, nunca estágio com prazo inventado.
    public sealed record LinhaReguaValidacao(
        Guid ContratoId,
        string StatusContrato,
        int QuantidadeContratada,
        int? DiasCarencia,
        int? DiasAteRestrito,
        int? DiasAteSuspensao,
        int? PrazoXDias,
        int? DiasAteCancelamento,
        string ModoAplicacaoEstagios,
        bool AdiarEfeitoFimSemana,
        int? EstagioConfirmado);
}
