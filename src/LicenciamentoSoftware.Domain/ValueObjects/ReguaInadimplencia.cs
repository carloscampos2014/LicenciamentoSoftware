namespace LicenciamentoSoftware.Domain.ValueObjects;

/// <summary>
/// Prazos da régua de inadimplência vigentes de um contrato
/// (decisão 0.1: escolha do vendedor com sugestão pré-selecionada,
/// gravada como dados em configuracao_regua — nunca constantes
/// no código). Dias contados de atraso a partir do vencimento
/// do título que manda: carência até DiasCarencia, restrito até
/// a véspera de DiasAteSuspensao, suspenso a partir dele e
/// cancelado a partir de DiasAteCancelamento (decisão E5,
/// sugestão 90). PrazoXDias é o prazo X por usuário (0.1), que
/// acompanha a suspensão salvo se o vendedor desacoplar.
/// </summary>
public sealed record PrazosRegua(
    int DiasCarencia,
    int DiasAteRestrito,
    int DiasAteSuspensao,
    int PrazoXDias,
    int DiasAteCancelamento);

/// <summary>
/// Título candidato a mandar na régua: só título aberto com
/// saldo maior que zero manda (spec Fase 2, seção 4.1). Título
/// baixado, cancelado ou renegociado não manda; baixa parcial
/// reduz o saldo mas não zera o relógio (ambiguidade A3).
/// </summary>
public sealed record TituloAbertoRegua(
    Guid Id,
    int Numero,
    DateTime Vencimento,
    long SaldoCentavos,
    string Status);

/// <summary>
/// Estágio calculado da régua (tarefa 2.1): 0 a vencer,
/// 1 vencido, 2 tolerância, 3 restrito, 4 suspenso,
/// 5 cancelado. ProximoMarcoEm/ProximoEstagio dizem quando o
/// estágio sobe se nada for pago — é o prazo que a validação
/// devolve ao software do vendedor (decisão E6, tarefa 2.3).
/// </summary>
public sealed record ResultadoRegua(
    int Estagio,
    string StatusFinanceiro,
    int DiasAtraso,
    Guid? TituloQueMandaId,
    DateTime? VencimentoTituloQueManda,
    long? SaldoTituloQueMandaCentavos,
    DateTime? ProximoMarcoEm,
    int? ProximoEstagio);

/// <summary>
/// Cálculo do estágio da licença na régua de inadimplência
/// (spec Fase 2, tarefa 2.1, decisão E1): função pura, sem
/// relógio escondido — recebe os títulos, os prazos vigentes
/// do contrato e a data de referência, e devolve o estágio.
/// Estágio é sempre calculado na leitura, nunca digitado nem
/// gravado; mudar o prazo no contrato recalcula na hora, sem
/// editar a licença. O que se grava é só o estágio duro
/// confirmado pelo vendedor (tarefa 2.6).
///
/// Leitura dos estágios sobre a tabela da 0.1 (interpretação
/// registrada na ambiguidade A1 da spec): 0 até o vencimento;
/// 1 no primeiro dia de atraso; 2 do segundo dia até o fim da
/// carência; 3 do fim da carência até a véspera da suspensão;
/// 4 a partir do dia de suspensão; 5 a partir do prazo de
/// cancelamento. O título que manda é o mais antigo em aberto
/// com saldo (ambiguidade A4); compra única quitada não tem
/// título aberto e nunca entra na régua. Contrato cancelado ou
/// encerrado não calcula régua: devolve o estado final.
/// </summary>
public static class ReguaInadimplencia
{
    private static readonly TimeZoneInfo FusoSaoPaulo =
        TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo");

    /// <summary>
    /// Data de referência da régua (decisão E7): o "hoje" é a
    /// data em America/Sao_Paulo, com virada à meia-noite local
    /// — cálculo sempre por data, vencimento e baixa sem hora.
    /// </summary>
    public static DateTime DataReferencia(DateTimeOffset agoraUtc)
        => TimeZoneInfo.ConvertTime(agoraUtc, FusoSaoPaulo).Date;

    public static ResultadoRegua Calcular(
        string statusContrato,
        IReadOnlyList<TituloAbertoRegua> titulos,
        PrazosRegua prazos,
        DateTime dataReferencia)
    {
        // Estado final não calcula régua (seção 4.1): cancelado
        // é o estágio 5 já aplicado; encerrado (compra única
        // quitada) está fora da régua.
        if (statusContrato == "cancelado")
            return new ResultadoRegua(
                5, StatusFinanceiro(5), 0, null, null, null, null, null);
        if (statusContrato == "encerrado")
            return new ResultadoRegua(
                0, StatusFinanceiro(0), 0, null, null, null, null, null);

        var tituloQueManda = titulos
            .Where(t => t.Status == "aberto" && t.SaldoCentavos > 0)
            .OrderBy(t => t.Vencimento.Date)
            .ThenBy(t => t.Numero)
            .FirstOrDefault();

        if (tituloQueManda is null)
            return new ResultadoRegua(
                0, StatusFinanceiro(0), 0, null, null, null, null, null);

        var vencimento = tituloQueManda.Vencimento.Date;
        var diasAtraso = (dataReferencia.Date - vencimento).Days;
        var estagio = EstagioParaDias(diasAtraso, prazos);

        // Próximo marco: primeiro limiar futuro em que o estágio
        // sobe, se nada for pago. Limiares candidatos são os
        // dias em que cada estágio pode começar; o estágio de
        // cada limiar é calculado, não presumido, porque prazos
        // fora do padrão (ex.: carência 0) pulam estágios.
        DateTime? proximoMarcoEm = null;
        int? proximoEstagio = null;
        var limiares = new[]
        {
            1,
            2,
            prazos.DiasCarencia + 1,
            prazos.DiasAteSuspensao,
            prazos.DiasAteCancelamento,
        };
        foreach (var limiar in limiares
                     .Where(l => l > diasAtraso)
                     .Distinct()
                     .OrderBy(l => l))
        {
            var estagioNoLimiar = EstagioParaDias(limiar, prazos);
            if (estagioNoLimiar > estagio)
            {
                proximoMarcoEm = vencimento.AddDays(limiar);
                proximoEstagio = estagioNoLimiar;
                break;
            }
        }

        return new ResultadoRegua(
            estagio,
            StatusFinanceiro(estagio),
            Math.Max(diasAtraso, 0),
            tituloQueManda.Id,
            vencimento,
            tituloQueManda.SaldoCentavos,
            proximoMarcoEm,
            proximoEstagio);
    }

    private static int EstagioParaDias(int diasAtraso, PrazosRegua prazos)
    {
        if (diasAtraso <= 0) return 0;
        if (diasAtraso >= prazos.DiasAteCancelamento) return 5;
        if (diasAtraso >= prazos.DiasAteSuspensao) return 4;
        if (diasAtraso > prazos.DiasCarencia) return 3;
        // Dentro da carência: primeiro dia é "vencido" (1), o
        // restante da carência é "tolerância" (2) — leitura A1.
        return diasAtraso == 1 ? 1 : 2;
    }

    private static string StatusFinanceiro(int estagio) => estagio switch
    {
        0 => "a_vencer",
        1 => "vencida",
        2 => "tolerancia",
        3 => "restrita",
        4 => "suspensa",
        _ => "cancelada",
    };
}
