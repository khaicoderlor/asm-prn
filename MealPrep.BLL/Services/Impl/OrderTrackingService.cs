using BusinessObjects.Entities;
using BusinessObjects.Enums;
using MealPrep.BLL.Services.Interfaces;
using MealPrep.DAL.Data;
using Microsoft.EntityFrameworkCore;

namespace MealPrep.BLL.Services;

// ── DTOs ──────────────────────────────────────────────────────────────────────

public class UserOrderDto
{
    public int OrderId { get; set; }
    public DateOnly DeliveryDate { get; set; }
    public string SlotName { get; set; } = "";
    public OrderStatus Status { get; set; }
    public string? ShipperName { get; set; }
    public string? ShipperPhone { get; set; }
    public List<UserOrderItemDto> Items { get; set; } = [];
}

public class UserOrderItemDto
{
    public int OrderItemId { get; set; }
    public int MealId { get; set; }
    public string MealName { get; set; } = "";
    public string[] MealImages { get; set; } = [];
    public OrderItemStatus Status { get; set; }
    public bool IsDelivered => DeliveredAt.HasValue;
    public DateTime? DeliveredAt { get; set; }
    public string[] ProofImageUrls { get; set; } = [];
    public string DeliverySlotName { get; set; } = "";
    public bool HasRated { get; set; }
    public DateOnly DeliveryDate { get; set; }
}

// ── Interface ─────────────────────────────────────────────────────────────────

public interface IOrderTrackingService
{
    Task<List<UserOrderDto>> GetUserOrdersAsync(Guid userId, int take = 20);
    Task<UserOrderDto?> GetOrderDetailAsync(int orderId, Guid userId);
    Task ConfirmReceiptAsync(int orderId, Guid userId);
    Task<(int orderId, bool orderFullyConfirmed)> ConfirmOrderItemReceiptAsync(int orderItemId, Guid userId);
    Task ReportMissingOrderAsync(int orderId, Guid userId, string note);
    Task TryAutoConfirmDeliveredOrdersAsync();
}

// ── Implementation ────────────────────────────────────────────────────────────

public class OrderTrackingService : IOrderTrackingService
{
    private readonly AppDbContext _ctx;
    private readonly IS3Service _s3;

    public OrderTrackingService(AppDbContext ctx, IS3Service s3) => (_ctx, _s3) = (ctx, s3);

    public async Task<List<UserOrderDto>> GetUserOrdersAsync(Guid userId, int take = 20)
    {
        var orders = await _ctx
            .Orders.Include(o => o.Shipper)
            .Include(o => o.Items)
                .ThenInclude(oi => oi.Meal)
            .Include(o => o.Items)
                .ThenInclude(oi => oi.DeliverySlot)
            .Where(o => o.UserId == userId)
            .OrderByDescending(o => o.DeliveryDate)
            .Take(take)
            .ToListAsync();

        var ratedOrderItemIds = await _ctx
            .MealRatings.Where(r => r.UserId == userId)
            .Select(r => r.OrderItemId)
            .ToListAsync();

        return orders
            .Select(o => new UserOrderDto
            {
                OrderId = o.Id,
                DeliveryDate = o.DeliveryDate,
                SlotName = o.Items.FirstOrDefault()?.DeliverySlot?.Name ?? "—",
                Status = o.Status,
                ShipperName = o.Shipper?.FullName,
                ShipperPhone = o.Shipper?.PhoneNumber,
                Items = o
                    .Items.OrderBy(oi => oi.DeliverySlot?.Name ?? "")
                    .Select(oi => new UserOrderItemDto
                    {
                        OrderItemId = oi.Id,
                        MealId = oi.MealId,
                        MealName = oi.Meal?.Name ?? "",
                        MealImages = _s3.ResolveMealImageUrls(oi.Meal?.Images ?? []),
                        Status = oi.Status,
                        DeliveredAt = oi.DeliveredAt,
                        ProofImageUrls =
                            oi.ImageS3Keys?.Select(k => _s3.GetPresignedUrl(k, 24)).ToArray() ?? [],
                        DeliverySlotName = oi.DeliverySlot?.Name ?? "—",
                        HasRated = ratedOrderItemIds.Contains(oi.Id),
                        DeliveryDate = o.DeliveryDate,
                    })
                    .ToList(),
            })
            .ToList();
    }

    public async Task<UserOrderDto?> GetOrderDetailAsync(int orderId, Guid userId)
    {
        var orders = await GetUserOrdersAsync(userId, 50);
        return orders.FirstOrDefault(o => o.OrderId == orderId);
    }

    public async Task ConfirmReceiptAsync(int orderId, Guid userId)
    {
        var order =
            await _ctx.Orders.Include(o => o.Items)
                .FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == userId)
            ?? throw new InvalidOperationException("Order not found.");

        if (order.Status != OrderStatus.Delivered && order.Status != OrderStatus.Disputed)
            throw new InvalidOperationException("Chỉ có thể xác nhận đơn đã giao hoặc đang tranh chấp.");

        order.Status = OrderStatus.ConfirmedByUser;
        // Đồng bộ tất cả items chưa xác nhận → ConfirmedByUser
        foreach (var item in order.Items.Where(i => i.Status == OrderItemStatus.Delivered))
            item.Status = OrderItemStatus.ConfirmedByUser;
        await _ctx.SaveChangesAsync();
    }

    public async Task TryAutoConfirmDeliveredOrdersAsync()
    {
        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-60);
        bool changed = false;

        // 1. Auto-confirm từng OrderItem đã giao quá 60 phút
        var deliveredItems = await _ctx.OrderItems
            .Include(oi => oi.Order).ThenInclude(o => o!.Items)
            .Where(oi => oi.Status == OrderItemStatus.Delivered
                         && oi.DeliveredAt != null
                         && oi.DeliveredAt <= cutoff)
            .ToListAsync();

        var affectedOrderIds = new HashSet<int>();
        foreach (var item in deliveredItems)
        {
            item.Status = OrderItemStatus.ConfirmedByUser;
            affectedOrderIds.Add(item.OrderId);
            changed = true;
        }

        // Kiểm tra đơn nào tất cả items đã xác nhận → cập nhật Order.Status
        foreach (var oid in affectedOrderIds)
        {
            var ord = await _ctx.Orders.Include(o => o.Items).FirstAsync(o => o.Id == oid);
            if (ord.Items.All(i => i.Status == OrderItemStatus.ConfirmedByUser
                                   || i.Status == OrderItemStatus.Cancelled))
                ord.Status = OrderStatus.ConfirmedByUser;
        }

        // 2. Order.Status == Delivered mà chưa có DeliveredAt → set timestamp, bắt đầu đếm
        var ordersNoTs = await _ctx.Orders
            .Where(o => o.Status == OrderStatus.Delivered && o.DeliveredAt == null)
            .ToListAsync();
        foreach (var o in ordersNoTs) { o.DeliveredAt = now; changed = true; }

        // 3. Fallback: Order.Status == Delivered đã quá 60 phút → auto-confirm cả đơn
        var ordersPastCutoff = await _ctx.Orders
            .Include(o => o.Items)
            .Where(o => o.Status == OrderStatus.Delivered
                        && o.DeliveredAt != null
                        && o.DeliveredAt <= cutoff)
            .ToListAsync();
        foreach (var o in ordersPastCutoff)
        {
            foreach (var item in o.Items.Where(i => i.Status == OrderItemStatus.Delivered))
                item.Status = OrderItemStatus.ConfirmedByUser;
            o.Status = OrderStatus.ConfirmedByUser;
            changed = true;
        }

        if (changed)
            await _ctx.SaveChangesAsync();
    }

    public async Task ReportMissingOrderAsync(int orderId, Guid userId, string note)
    {
        var order =
            await _ctx.Orders.FirstOrDefaultAsync(o => o.Id == orderId && o.UserId == userId)
            ?? throw new InvalidOperationException("Order not found.");

        order.Status = OrderStatus.Disputed;
        await _ctx.SaveChangesAsync();
    }

    public async Task<(int orderId, bool orderFullyConfirmed)> ConfirmOrderItemReceiptAsync(
        int orderItemId, Guid userId)
    {
        var item = await _ctx.OrderItems
            .Include(oi => oi.Order).ThenInclude(o => o!.Items)
            .FirstOrDefaultAsync(oi => oi.Id == orderItemId && oi.Order!.UserId == userId)
            ?? throw new InvalidOperationException("Order item not found.");

        if (item.Status != OrderItemStatus.Delivered)
            throw new InvalidOperationException("Chỉ có thể xác nhận món đã được giao.");

        item.Status = OrderItemStatus.ConfirmedByUser;

        var order = item.Order!;
        bool allConfirmed = order.Items.All(
            i => i.Status == OrderItemStatus.ConfirmedByUser
              || i.Status == OrderItemStatus.Cancelled);

        if (allConfirmed)
            order.Status = OrderStatus.ConfirmedByUser;

        await _ctx.SaveChangesAsync();
        return (order.Id, allConfirmed);
    }
}
