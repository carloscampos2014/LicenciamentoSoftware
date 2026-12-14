using LicenciamentoSoftware.Domain.Exceptions;
using LicenciamentoSoftware.Domain.ValueObjects;

namespace LicenciamentoSoftware.Domain.Entities;

/// <summary>
/// Contrato de venda de licença pelo vendedor (módulo financeiro,
/// Fase 1, tarefas 1.1/1.2).
///
/// Decisão D1 (Carlos, 11/12/2026): o contrato só nasce sobre uma
/// licença EXISTENTE ainda não vinculada a nenhum contrato, e é um
/// contrato por licença para sempre. Produto/módulos e cliente
/// final são herdados dessa licença; cliente_nome/documento/contato
/// são a fotografia no momento do cadastro.
///
/// As escolhas 0.2/0.3/0.4 e a da D2 são do vendedor, gravadas no
/// contrato (sugestões aprovadas vêm pré-selecionadas na tela).
/// O valor do período é calculado no servidor (decisão D4) e nunca
/// aceito da requisição.
/// </summary>
public sealed class Contrato
{
    public Guid Id { get; private set; }
    public Guid IdCliente { get; private set; }
    public Guid ClienteFinalId { get; private set; }
    public string ClienteNome { get; private set; } = string.Empty;
    public string? ClienteDocumento { get; private set; }
    public string? ClienteContato { get; private set; }
    public Guid LicencaId { get; private set; }
    public string Tipo { get; private set; } = string.Empty;
    public string? Periodicidade { get; private set; }
    public string TipoContagem { get; private set; } = string.Empty;
    public int QuantidadeContratada { get; private set; }
    public long PrecoUnitarioCentavos { get; private set; }
    public decimal DescontoPercentual { get; private set; }
    public long ValorPeriodoCentavos { get; private set; }
    public DateTime DataInicio { get; private set; }
    public int DiaVencimento { get; private set; }
    public int PeriodoTesteDias { get; private set; }
    public int? NumeroParcelas { get; private set; }
    public bool GerarPrimeiroTituloAutomatico { get; private set; }
    public string PoliticaPosQuitacao { get; private set; } = string.Empty;
    public string RegraAmpliacao { get; private set; } = string.Empty;
    public string RegraTransferencia { get; private set; } = string.Empty;
    public string PoliticaDevolucao { get; private set; } = string.Empty;
    public string? ReferenciaFiscal { get; private set; }
    // Antecedência da geração automática do próximo título
    // (Fase 3, decisão F2): escolha do vendedor entre 10 e 5
    // dias, 10 pré-selecionado. A automação em si é job da
    // plataforma para todos (F1) — não há interruptor.
    public int AntecedenciaGeracaoDias { get; private set; } = 10;
    public string Status { get; private set; } = "ativo";
    public DateTime CriadoEm { get; private set; }

    private Contrato() { }

    public static Contrato Criar(
        Guid idCliente,
        Guid clienteFinalId,
        string clienteNome,
        string? clienteDocumento,
        string? clienteContato,
        Guid licencaId,
        string tipo,
        string? periodicidade,
        string tipoContagem,
        int quantidadeContratada,
        long precoUnitarioCentavos,
        decimal descontoPercentual,
        DateTime dataInicio,
        int diaVencimento,
        int periodoTesteDias,
        int? numeroParcelas,
        bool gerarPrimeiroTituloAutomatico,
        string politicaPosQuitacao,
        string regraAmpliacao,
        string regraTransferencia,
        string politicaDevolucao,
        string? referenciaFiscal,
        int antecedenciaGeracaoDias = 10)
    {
        if (idCliente == Guid.Empty)
            throw new DomainException("IdCliente é obrigatório.");
        if (licencaId == Guid.Empty)
            throw new DomainException(
                "Contrato só nasce sobre uma licença existente (decisão D1).");
        if (tipo is not ("assinatura" or "compra_unica"))
            throw new DomainException("Tipo de contrato inválido.");
        if (tipo == "assinatura" && periodicidade is not
                ("mensal" or "trimestral" or "quadrimestral" or "semestral" or "anual"))
            throw new DomainException("Assinatura exige uma periodicidade válida.");
        if (tipo == "compra_unica" && periodicidade is not null)
            throw new DomainException("Compra única não tem periodicidade.");
        if (tipoContagem is not ("usuario" or "instalacao"))
            throw new DomainException("Tipo de contagem inválido.");
        if (quantidadeContratada < 1)
            throw new DomainException("Quantidade contratada deve ser ao menos 1.");
        if (precoUnitarioCentavos <= 0)
            throw new DomainException("Preço unitário deve ser maior que zero.");
        if (descontoPercentual < 0 || descontoPercentual > 100)
            throw new DomainException("Desconto percentual deve estar entre 0 e 100.");
        if (diaVencimento is < 1 or > 31)
            throw new DomainException("Dia de vencimento deve estar entre 1 e 31.");
        if (periodoTesteDias < 0)
            throw new DomainException("Período de teste não pode ser negativo.");
        if (numeroParcelas is < 1)
            throw new DomainException("Número de parcelas deve ser ao menos 1.");
        if (antecedenciaGeracaoDias is not (5 or 10))
            throw new DomainException(
                "Antecedência da geração do título deve ser 5 ou 10 dias.");

        var meses = CalculoFinanceiro.MesesPorPeriodicidade(periodicidade);

        return new Contrato
        {
            Id = Guid.NewGuid(),
            IdCliente = idCliente,
            ClienteFinalId = clienteFinalId,
            ClienteNome = clienteNome.Trim(),
            ClienteDocumento = clienteDocumento,
            ClienteContato = clienteContato,
            LicencaId = licencaId,
            Tipo = tipo,
            Periodicidade = periodicidade,
            TipoContagem = tipoContagem,
            QuantidadeContratada = quantidadeContratada,
            PrecoUnitarioCentavos = precoUnitarioCentavos,
            DescontoPercentual = descontoPercentual,
            ValorPeriodoCentavos = CalculoFinanceiro.ValorPeriodoCentavos(
                quantidadeContratada, precoUnitarioCentavos, meses, descontoPercentual),
            DataInicio = dataInicio.Date,
            DiaVencimento = diaVencimento,
            PeriodoTesteDias = periodoTesteDias,
            NumeroParcelas = tipo == "compra_unica" ? numeroParcelas ?? 1 : null,
            GerarPrimeiroTituloAutomatico = gerarPrimeiroTituloAutomatico,
            PoliticaPosQuitacao = politicaPosQuitacao,
            RegraAmpliacao = regraAmpliacao,
            RegraTransferencia = regraTransferencia,
            PoliticaDevolucao = politicaDevolucao,
            ReferenciaFiscal = referenciaFiscal,
            AntecedenciaGeracaoDias = antecedenciaGeracaoDias,
            Status = "ativo",
            CriadoEm = DateTime.UtcNow,
        };
    }
}
