using BusinessObjects.Entities;

namespace MealPrep.BLL.Services.Interfaces;

public interface IMomoService
{
    Task<string> CreatePaymentRequestAsync(Payment payment, string returnUrl, string ipnUrl);

    /// <summary>AccessKey dùng để build raw signature cho IPN callback</summary>
    string AccessKey { get; }

    /// <summary>
    /// Verify signature from MoMo callback
    /// </summary>
    bool VerifySignature(string rawData, string signature);
}
