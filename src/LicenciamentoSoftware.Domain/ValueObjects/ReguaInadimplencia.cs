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
/// aplicado — 3/4 pelo job automático (H2, tarefa 5.4), 5
/// confirmado pelo vendedor.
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

    /// <summary>
    /// Agora em America/Sao_Paulo (decisão E7), para o
    /// carimbo de geração do PDF da fatura (tarefa 3.5)
    /// e demais registros com hora do vendedor.
    /// </summary>
    public static DateTime AgoraLocal(DateTimeOffset agoraUtc)
        => TimeZoneInfo.ConvertTime(agoraUtc, FusoSaoPaulo).DateTime;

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

    /// <summary>Nome do status financeiro de um estágio aplicado.</summary>
    public static string StatusDoEstagio(int estagio) =>
        StatusFinanceiro(estagio);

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


/// <summary>
/// Estágio aplicado (efeito que já vale) derivado do calculado
/// (tarefa 2.6, decisões E1/E7; Fase 5, tarefa 5.4, decisão
/// H2): restrito (3) e suspenso (4) são automáticos para
/// TODOS, sem flag nem interruptor do vendedor — o modo
/// manual/automático gravado no contrato (E2) não decide mais
/// nada nos estágios 3 e 4. Quem aplica é o job diário das
/// 00:55, depois do aviso de tolerância da tarefa 3.3, e a
/// aplicação fica gravada (confirmacao_estagio com origem
/// automática); sem aplicação gravada, o aplicado fica no teto
/// do último estágio gravado (ou em 2, tolerância, quando nada
/// foi gravado) — nunca entra antes do aviso nem antes do
/// job do dia. O cancelamento (5) continua sempre pedindo
/// confirmação do vendedor (H5, tarefa 5.5). Com o adiamento de fim de
/// semana/feriado ligado pelo vendedor (E7, sugestão desligada),
/// o efeito de um estágio duro que começaria em sábado, domingo
/// ou feriado nacional só vale no próximo dia útil — o calculado
/// e os encargos não mudam. AguardandoConfirmacao diz só que o
/// cancelamento (5) calculado ainda espera o clique do
/// vendedor; restrito/suspenso calculado sem aplicação gravada
/// não aguarda clique nenhum, aguarda o job (e o aviso).
/// EfeitoAdiadoAte diz quando o efeito adiado passa a valer.
/// </summary>
public sealed record ResultadoEstagioAplicado(
    int Estagio,
    string StatusFinanceiro,
    bool AguardandoConfirmacao,
    DateTime? EfeitoAdiadoAte);

public static class EstagioAplicadoRegua
{
    public static ResultadoEstagioAplicado Calcular(
        ResultadoRegua calculado,
        PrazosRegua prazos,
        string modoAplicacaoEstagios,
        int? estagioConfirmado,
        bool adiarEfeitoFimSemana,
        DateTime dataReferencia)
    {
        // H2 (Fase 5, tarefa 5.4): o modo gravado no contrato
        // não é mais interruptor — o parâmetro fica só para os
        // chamadores existentes não mudarem de assinatura, e o
        // valor histórico continua exposto nas telas/API.
        _ = modoAplicacaoEstagios;
        var estagioCalculado = calculado.Estagio;
        int aplicado;
        if (estagioCalculado <= 2)
        {
            aplicado = estagioCalculado;
        }
        else
        {
            // 3/4 valem quando a aplicação automática está
            // gravada (job das 00:55, depois do aviso de
            // tolerância); 5 só com a confirmação do vendedor.
            // Sem gravação, teto em tolerância (2) ou no último
            // estágio gravado — pagamento que quita derruba o
            // calculado e o aplicado volta junto na leitura (E1).
            var teto = Math.Max(2, estagioConfirmado ?? 2);
            aplicado = Math.Min(estagioCalculado, teto);
        }

        DateTime? efeitoAdiadoAte = null;
        if (adiarEfeitoFimSemana
            && calculado.VencimentoTituloQueManda is { } vencimento)
        {
            // Só o degrau novo adia (E7): se o calculado já
            // passou do aplicado gravado (ex.: restrito
            // gravado, suspensão calculada no sábado), o
            // restrito continua valendo no fim de semana e a
            // suspensão entra no próximo dia útil — a data
            // vai em EfeitoAdiadoAte. Se o próprio estágio
            // aplicado é o que começaria no fim de semana,
            // ele espera o dia útil e o aplicado fica no
            // degrau anterior.
            var alvo = Math.Min(estagioCalculado, 4);
            if (alvo > aplicado && alvo >= 3)
            {
                var inicioAlvo = vencimento.Date.AddDays(
                    LimiarDoEstagio(alvo, prazos));
                var efetivaAlvo = ProximoDiaUtil(inicioAlvo);
                if (dataReferencia.Date < efetivaAlvo)
                    efeitoAdiadoAte = efetivaAlvo;
            }
            else if (aplicado >= 3)
            {
                var inicioEstagio = vencimento.Date.AddDays(
                    LimiarDoEstagio(aplicado, prazos));
                var efetiva = ProximoDiaUtil(inicioEstagio);
                if (dataReferencia.Date < efetiva)
                {
                    efeitoAdiadoAte = efetiva;
                    aplicado = Math.Max(aplicado - 1, 2);
                }
            }
        }

        var aguardando = estagioCalculado >= 5
            && aplicado < estagioCalculado
            && efeitoAdiadoAte is null;
        return new ResultadoEstagioAplicado(
            aplicado,
            ReguaInadimplencia.StatusDoEstagio(aplicado),
            aguardando,
            efeitoAdiadoAte);
    }

    private static int LimiarDoEstagio(int estagio, PrazosRegua prazos) =>
        estagio switch
        {
            3 => prazos.DiasCarencia + 1,
            4 => prazos.DiasAteSuspensao,
            _ => prazos.DiasAteCancelamento,
        };

    private static DateTime ProximoDiaUtil(DateTime data)
    {
        var dia = data.Date;
        while (!EhDiaUtil(dia))
            dia = dia.AddDays(1);
        return dia;
    }

    /// <summary>
    /// Último dia útil (segunda a sexta, fora feriado nacional
    /// da E7) estritamente antes da data — a data em que o
    /// aviso prévio do estágio restritivo deve ser tentado
    /// (Fase 3, decisão F7, tarefa 3.2): se o restrito começa
    /// num sábado, o aviso tenta na sexta; se começa numa
    /// segunda, tenta na sexta anterior, nunca no fim de
    /// semana. Quem envia é a tarefa 3.3; aqui só a conta, na
    /// mesma lista de feriados do adiamento da E7.
    /// </summary>
    public static DateTime DiaUtilAnteriorA(DateTime data)
    {
        var dia = data.Date.AddDays(-1);
        while (!EhDiaUtil(dia))
            dia = dia.AddDays(-1);
        return dia;
    }

    private static bool EhDiaUtil(DateTime data) =>
        data.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
        && !EhFeriadoNacional(data);

    // Feriados nacionais (decisão E7): fixos mais Sexta-feira
    // Santa e Corpus Christi, derivados da Páscoa pelo computus
    // — sem API externa. A spec previa tabela de dados; a lista
    // nacional em código entrega o mesmo efeito sem tabela para
    // manter (ambiguidade registrada na PR da tarefa 2.6).
    private static bool EhFeriadoNacional(DateTime data)
    {
        if ((data.Month, data.Day) is (1, 1) or (4, 21) or (5, 1)
            or (9, 7) or (10, 12) or (11, 2) or (11, 15)
            or (11, 20) or (12, 25))
        {
            return true;
        }
        var pascoa = DomingoDePascoa(data.Year);
        return data.Date == pascoa.AddDays(-2)   // Sexta-feira Santa
            || data.Date == pascoa.AddDays(60);  // Corpus Christi
    }

    private static DateTime DomingoDePascoa(int ano)
    {
        var a = ano % 19;
        var b = ano / 100;
        var c = ano % 100;
        var d = b / 4;
        var e = b % 4;
        var f = (b + 8) / 25;
        var g = (b - f + 1) / 3;
        var h = (19 * a + b - d - g + 15) % 30;
        var i = c / 4;
        var k = c % 4;
        var l = (32 + 2 * e + 2 * i - h - k) % 7;
        var m = (a + 11 * h + 22 * l) / 451;
        var mes = (h + l - 7 * m + 114) / 31;
        var dia = (h + l - 7 * m + 114) % 31 + 1;
        return new DateTime(ano, mes, dia);
    }
}

/// <summary>
/// Devolução proporcional do cancelamento por inadimplência
/// (decisões 0.4/E5, tarefa 2.6): a plataforma calcula e
/// registra o valor a acertar; quem paga é o vendedor, fora da
/// plataforma. Política "sem_devolucao" do contrato devolve
/// zero. Na proporcional, devolve-se a fração do principal já
/// baixado (líquido de estornos) correspondente ao tempo não
/// usado do horizonte contratado — compra única: os meses das
/// parcelas desde o início; assinatura: o período corrente.
/// A fórmula exata não estava fechada na spec (só "proporcional
/// ao período não usado"); esta leitura está registrada como
/// ambiguidade na PR da tarefa 2.6 para o Carlos conferir.
/// </summary>
public static class DevolucaoProporcional
{
    public static long CalcularCentavos(
        string? politicaDevolucao,
        long totalPagoPrincipalCentavos,
        DateTime horizonteInicio,
        DateTime horizonteFimExclusivo,
        DateTime dataCancelamento)
    {
        if (politicaDevolucao != "proporcional"
            || totalPagoPrincipalCentavos <= 0)
        {
            return 0;
        }
        var diasHorizonte =
            (horizonteFimExclusivo.Date - horizonteInicio.Date).Days;
        if (diasHorizonte <= 0)
            return 0;
        var diasUsados = Math.Clamp(
            (dataCancelamento.Date - horizonteInicio.Date).Days,
            0, diasHorizonte);
        var diasNaoUsados = diasHorizonte - diasUsados;
        return (long)Math.Round(
            (decimal)totalPagoPrincipalCentavos
                * diasNaoUsados / diasHorizonte,
            MidpointRounding.AwayFromZero);
    }
}
