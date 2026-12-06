namespace Cardsift.Detection;

/// <summary>Card brand identified from the issuer identification number (IIN) range.</summary>
public enum CardBrand
{
    /// <summary>No brand matched.</summary>
    Unknown = 0,
    /// <summary>Visa.</summary>
    Visa,
    /// <summary>Mastercard.</summary>
    Mastercard,
    /// <summary>American Express.</summary>
    AmericanExpress,
    /// <summary>Discover.</summary>
    Discover,
    /// <summary>JCB.</summary>
    Jcb,
    /// <summary>Diners Club.</summary>
    DinersClub,
    /// <summary>UnionPay.</summary>
    UnionPay,
    /// <summary>Maestro.</summary>
    Maestro,
    /// <summary>Mir.</summary>
    Mir,
    /// <summary>Troy.</summary>
    Troy,
}

/// <summary>Helpers for <see cref="CardBrand"/>.</summary>
public static class CardBrandExtensions
{
    /// <summary>Stable lowercase name used in reports, for example <c>american_express</c>.</summary>
    public static string ToReportName(this CardBrand brand) => brand switch
    {
        CardBrand.Visa => "visa",
        CardBrand.Mastercard => "mastercard",
        CardBrand.AmericanExpress => "american_express",
        CardBrand.Discover => "discover",
        CardBrand.Jcb => "jcb",
        CardBrand.DinersClub => "diners_club",
        CardBrand.UnionPay => "unionpay",
        CardBrand.Maestro => "maestro",
        CardBrand.Mir => "mir",
        CardBrand.Troy => "troy",
        _ => "unknown",
    };
}
