using Dapper;
using LicenciamentoSoftware.Application.Licenca.Abstractions;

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
}
