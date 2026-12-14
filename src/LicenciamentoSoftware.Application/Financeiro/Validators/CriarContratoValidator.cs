using FluentValidation;
using LicenciamentoSoftware.Application.Financeiro.Commands;

namespace LicenciamentoSoftware.Application.Financeiro.Validators;

public sealed class CriarContratoValidator : AbstractValidator<CriarContratoCommand>
{
    private static readonly string[] Periodicidades =
        ["mensal", "trimestral", "quadrimestral", "semestral", "anual"];

    public CriarContratoValidator()
    {
        RuleFor(x => x.IdCliente).NotEmpty()
            .WithMessage("IdCliente é obrigatório.");
        RuleFor(x => x.LicencaId).NotEmpty()
            .WithMessage("Selecione uma licença existente sem contrato (decisão D1).");

        RuleFor(x => x.Tipo)
            .Must(t => t is "assinatura" or "compra_unica")
            .WithMessage("Tipo de contrato deve ser assinatura ou compra única.");

        RuleFor(x => x.Periodicidade)
            .Must(p => p is not null && Periodicidades.Contains(p))
            .When(x => x.Tipo == "assinatura")
            .WithMessage("Assinatura exige periodicidade: mensal, trimestral, quadrimestral, semestral ou anual.");

        RuleFor(x => x.Periodicidade)
            .Null()
            .When(x => x.Tipo == "compra_unica")
            .WithMessage("Compra única não tem periodicidade.");

        RuleFor(x => x.DataInicio)
            .NotEqual(default(DateTime))
            .WithMessage("Data de início é obrigatória.");

        RuleFor(x => x.DiaVencimento).InclusiveBetween(1, 31)
            .WithMessage("Dia de vencimento deve estar entre 1 e 31.");

        RuleFor(x => x.PeriodoTesteDias).GreaterThanOrEqualTo(0)
            .WithMessage("Período de teste não pode ser negativo.");

        RuleFor(x => x.TipoContagem)
            .Must(t => t is "usuario" or "instalacao")
            .WithMessage("Tipo de contagem deve ser por usuário ou por instalação.");

        RuleFor(x => x.QuantidadeContratada).GreaterThanOrEqualTo(1)
            .WithMessage("Quantidade contratada deve ser ao menos 1.");

        RuleFor(x => x.PrecoUnitarioCentavos).GreaterThan(0)
            .WithMessage("Preço unitário deve ser maior que zero.");

        RuleFor(x => x.DescontoPercentual).InclusiveBetween(0, 100)
            .WithMessage("Desconto percentual deve estar entre 0 e 100.");

        RuleFor(x => x.NumeroParcelas)
            .InclusiveBetween(1, 60)
            .When(x => x.NumeroParcelas.HasValue)
            .WithMessage("Número de parcelas deve estar entre 1 e 60.");

        RuleFor(x => x.ReferenciaFiscal).MaximumLength(300)
            .When(x => x.ReferenciaFiscal is not null)
            .WithMessage("Referência fiscal não pode ter mais de 300 caracteres.");

        RuleFor(x => x.PoliticaPosQuitacao)
            .Must(p => p is "fim_vigencia_anterior" or "data_baixa" or "hibrida")
            .WithMessage("Política pós-quitação inválida.");

        RuleFor(x => x.RegraAmpliacao)
            .Must(r => r is "proximo_titulo" or "pro_rata")
            .WithMessage("Regra de ampliação inválida.");

        RuleFor(x => x.RegraTransferencia)
            .Must(r => r is "transferencia_gratuita" or "nova_compra")
            .WithMessage("Regra de transferência inválida.");

        RuleFor(x => x.PoliticaDevolucao)
            .Must(p => p is "proporcional" or "sem_devolucao")
            .WithMessage("Política de devolução inválida.");

        // Régua escolhida pelo vendedor precisa respeitar a mesma
        // ordem que o banco exige: carência < restrito < suspensão.
        RuleFor(x => x.Regua)
            .Must(r => r is null
                || (r.DiasCarencia >= 0
                    && r.DiasCarencia < r.DiasAteRestrito
                    && r.DiasAteRestrito < r.DiasAteSuspensao
                    && r.PrazoXDias >= 0))
            .WithMessage("Prazos da régua devem seguir carência < restrito < suspensão, com suspensão maior que zero.");

        // Escolhas da Fase 2 (tarefa 2.6): cancelamento depois da
        // suspensão e encargos não negativos (E3/E5); modo de
        // aplicação manual ou automático (E2).
        RuleFor(x => x.Regua)
            .Must(r => r is null
                || ((r.DiasAteCancelamento is null
                        || r.DiasAteCancelamento > r.DiasAteSuspensao)
                    && (r.MultaPercentual is null
                        || r.MultaPercentual >= 0)
                    && (r.JurosMensalPercentual is null
                        || r.JurosMensalPercentual >= 0)))
            .WithMessage("Cancelamento deve ser depois da suspensão e encargos não podem ser negativos.");

        RuleFor(x => x.ModoAplicacaoEstagios)
            .Must(m => m is null or "manual" or "automatico")
            .WithMessage("Aplicação dos estágios deve ser manual ou automática.");

        // Antecedência da geração automática (Fase 3, decisão
        // F2): só 10 ou 5 dias, 10 pré-selecionado (nulo).
        RuleFor(x => x.AntecedenciaGeracaoDias)
            .Must(a => a is null or 5 or 10)
            .WithMessage("Antecedência da geração do título deve ser 5 ou 10 dias.");
    }
}
