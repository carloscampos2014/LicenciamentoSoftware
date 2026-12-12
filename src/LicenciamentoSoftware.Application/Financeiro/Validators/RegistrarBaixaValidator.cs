using FluentValidation;
using LicenciamentoSoftware.Application.Financeiro.Commands;

namespace LicenciamentoSoftware.Application.Financeiro.Validators;

/// <summary>
/// Campos da baixa manual (decisão D5): forma de recebimento em
/// lista fechada, valor positivo em centavos e data nunca futura
/// (retroativa pode — pagamento recebido ontem, lançado hoje).
/// A data é comparada com o dia UTC; o corte de fuso da régua é
/// assunto da Fase 2, como já registrado na 0.7.
/// </summary>
public sealed class RegistrarBaixaValidator
    : AbstractValidator<RegistrarBaixaCommand>
{
    /// <summary>Lista fechada da decisão D5 (mesma do CHECK da V013).</summary>
    public static readonly string[] FormasRecebimento =
        ["pix_manual", "transferencia", "boleto", "cartao", "dinheiro", "outro"];

    public RegistrarBaixaValidator()
    {
        RuleFor(x => x.TituloId).NotEmpty()
            .WithMessage("Título é obrigatório.");

        RuleFor(x => x.ValorCentavos).GreaterThan(0)
            .WithMessage("Valor recebido deve ser maior que zero.");

        RuleFor(x => x.FormaRecebimento)
            .Must(f => FormasRecebimento.Contains(f))
            .WithMessage(
                "Forma de recebimento inválida: use Pix manual, " +
                "transferência, boleto, cartão, dinheiro ou outro.");

        RuleFor(x => x.DataBaixa)
            .NotEqual(default(DateTime))
            .WithMessage("Data da baixa é obrigatória.")
            .Must(d => d.Date <= DateTime.UtcNow.Date)
            .WithMessage("Data da baixa não pode ser futura.");

        RuleFor(x => x.Observacao)
            .MaximumLength(500)
            .WithMessage("Observação deve ter no máximo 500 caracteres.");
    }
}

/// <summary>Estorno exige motivo (decisão D5) — vai para a trilha.</summary>
public sealed class EstornarBaixaValidator
    : AbstractValidator<EstornarBaixaCommand>
{
    public EstornarBaixaValidator()
    {
        RuleFor(x => x.BaixaId).NotEmpty()
            .WithMessage("Baixa é obrigatória.");

        RuleFor(x => x.Motivo)
            .NotEmpty()
            .WithMessage("Motivo do estorno é obrigatório.")
            .MaximumLength(500)
            .WithMessage("Motivo deve ter no máximo 500 caracteres.");
    }
}
