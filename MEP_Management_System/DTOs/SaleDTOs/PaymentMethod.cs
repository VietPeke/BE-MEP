namespace MEP_Management_System.DTOs.SaleDTOs;

public static class PaymentMethod
{
    public const string Cash = "Cash";
    public const string Transfer = "Transfer";
    public const string Combined = "Combined";
    /// <summary>Bán chịu: ghi nhận số tiền khách nợ, không phải tiền đã thu.</summary>
    public const string Debt = "Debt";
}
