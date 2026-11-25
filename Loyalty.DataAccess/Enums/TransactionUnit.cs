namespace Loyalty.DataAccess.Enums
{
    /// <summary>Tranzaksiya sətrindəki Points / BalanceAfter vahidi.</summary>
    public enum TransactionUnit : byte
    {
        /// <summary>Kartın növünə görə: möhür kartında möhür, qalanlarında xal / pul.</summary>
        Default = 0,
        /// <summary>"Cashback + Möhür" kartında möhür sətri.</summary>
        Stamps = 1
    }
}
