using MealPrep.BLL.Services;
using MealPrep.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace MealPrep.Web.Services;

/// <summary>
/// Background service chạy mỗi 5 phút, tự động xác nhận các đơn hàng ở trạng thái
/// Delivered quá 60 phút mà khách hàng chưa bấm xác nhận.
/// </summary>
public class AutoConfirmBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<OrderTrackingHub> _trackingHub;
    private readonly IHubContext<OrderHub> _orderHub;
    private readonly ILogger<AutoConfirmBackgroundService> _logger;

    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    public AutoConfirmBackgroundService(
        IServiceScopeFactory scopeFactory,
        IHubContext<OrderTrackingHub> trackingHub,
        IHubContext<OrderHub> orderHub,
        ILogger<AutoConfirmBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _trackingHub = trackingHub;
        _orderHub = orderHub;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AutoConfirmBackgroundService started — checking every {interval} min.", CheckInterval.TotalMinutes);

        // Chờ 1 phút sau khi app khởi động trước khi chạy lần đầu
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAutoConfirmAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "AutoConfirmBackgroundService: unhandled error during run.");
            }

            await Task.Delay(CheckInterval, stoppingToken);
        }
    }

    private async Task RunAutoConfirmAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var trackingService = scope.ServiceProvider.GetRequiredService<IOrderTrackingService>();
        var dal = scope.ServiceProvider.GetRequiredService<MealPrep.DAL.Data.AppDbContext>();

        // Lấy danh sách đơn quá hạn TRƯỚC khi auto-confirm để biết cần broadcast gì
        var cutoff = DateTime.UtcNow.AddMinutes(-60);
        var pendingOrders = (await dal.Orders
            .Where(o => o.Status == BusinessObjects.Enums.OrderStatus.Delivered
                        && o.DeliveredAt != null
                        && o.DeliveredAt <= cutoff)
            .ToListAsync(ct))                            // materialize IQueryable<Order> trước
            .Select(o => new { o.Id, o.UserId })         // rồi project trong memory
            .ToList();

        if (pendingOrders.Count == 0) return;

        await trackingService.TryAutoConfirmDeliveredOrdersAsync();

        _logger.LogInformation("AutoConfirm: {count} order(s) auto-confirmed.", pendingOrders.Count);

        // Broadcast real-time tới từng customer & admin
        foreach (var order in pendingOrders)
        {
            await _orderHub.Clients.Group("Admins")
                .SendAsync("ReceiveOrderStatusUpdate", order.Id, "ConfirmedByUser", "AutoConfirm", ct);
            await _trackingHub.Clients.Group("Tracking_Admins")
                .SendAsync("OrderStatusChanged", order.Id, "ConfirmedByUser", "AutoConfirm", ct);
            await _trackingHub.Clients.Group($"Tracking_User_{order.UserId}")
                .SendAsync("OrderStatusChanged", order.Id, "ConfirmedByUser", "AutoConfirm", ct);
        }
    }
}
