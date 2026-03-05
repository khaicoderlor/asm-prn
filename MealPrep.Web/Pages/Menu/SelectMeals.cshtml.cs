using System.Security.Claims;
using MealPrep.BLL.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MealPrep.Web.Pages.Menu;

[Authorize]
public class SelectMealsModel : PageModel
{
    private readonly IMenuService _menuService;
    private readonly ISubscriptionService _subscriptionService;
    private readonly IAiMenuService _aiMenuService;
    private readonly IUserService _userService;

    public SelectMealsModel(
        IMenuService menuService,
        ISubscriptionService subscriptionService,
        IAiMenuService aiMenuService,
        IUserService userService
    )
    {
        _menuService = menuService;
        _subscriptionService = subscriptionService;
        _aiMenuService = aiMenuService;
        _userService = userService;
    }

    public List<MealSummaryDto> AvailableMeals { get; private set; } = [];
    public List<(DateOnly Date, List<MealSummaryDto> Meals)> WeekSelections { get; private set; } = [];
    public DateOnly SubscriptionStart { get; private set; }
    public DateOnly SubscriptionEnd { get; private set; }
    public int MealsPerDay { get; private set; } = 1;
    public DateOnly ViewStart { get; private set; }
    public bool HasDeliveryAddress { get; private set; }
    public int? SubscriptionId { get; private set; }

    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public async Task<IActionResult> OnGetAsync(DateOnly? weekStart)
    {
        var sub = await _subscriptionService.GetActiveSubscriptionAsync(UserId);
        if (sub == null)
            return RedirectToPage("/Subscription/Plans");

        SubscriptionId = sub.Id;
        SubscriptionStart = sub.StartDate;
        SubscriptionEnd = sub.EndDate ?? sub.StartDate.AddDays(sub.Plan?.DurationDays ?? 30);
        MealsPerDay = Math.Clamp(sub.MealsPerDay, 1, 3);

        var profile = await _userService.GetUserProfileAsync(UserId);
        HasDeliveryAddress = !string.IsNullOrWhiteSpace(profile.DeliveryAddress);

        // View window: 7 days, clamp to subscription range
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var suggestedStart = weekStart ?? (today >= SubscriptionStart && today <= SubscriptionEnd ? today : SubscriptionStart);
        if (suggestedStart < SubscriptionStart)
            ViewStart = SubscriptionStart;
        else if (suggestedStart > SubscriptionEnd)
            ViewStart = SubscriptionEnd.DayNumber - SubscriptionStart.DayNumber >= 6 ? SubscriptionEnd.AddDays(-6) : SubscriptionStart;
        else
            ViewStart = suggestedStart;

        var viewEnd = ViewStart.AddDays(6);
        if (viewEnd > SubscriptionEnd)
            viewEnd = SubscriptionEnd;

        var allergiesClaim = User.FindFirstValue("Allergies") ?? "";
        var allergies = allergiesClaim.Split(',', StringSplitOptions.RemoveEmptyEntries);

        AvailableMeals = await _menuService.GetActiveMealsAsync(allergies);
        WeekSelections = await _menuService.GetSelectionsForDateRangeAsync(UserId, ViewStart, viewEnd);
        return Page();
    }

    public async Task<IActionResult> OnPostSaveDayAsync([FromBody] SaveDayRequestModel request)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (request.Date <= today)
            return new JsonResult(new { success = false, error = "Không thể thay đổi món đã chọn. Thời hạn chỉnh sửa là trước 00:00 ngày giao hàng." });

        var profile = await _userService.GetUserProfileAsync(UserId);
        if (string.IsNullOrWhiteSpace(profile.DeliveryAddress))
            return new JsonResult(new { success = false, error = "Vui lòng cập nhật địa chỉ giao hàng trước khi lưu thực đơn." });

        var sub = await _subscriptionService.GetActiveSubscriptionAsync(UserId);
        if (sub == null)
            return new JsonResult(new { success = false, error = "Không tìm thấy gói đăng ký đang hoạt động." });

        // Slot map dựa theo DeliveryTimeSlot của subscription
        // Morning=1, Afternoon=2, Evening=3
        var slotMap = sub.DeliveryTimeSlot switch
        {
            "Morning" => new[] { 1, 2, 3 },
            "Evening" => new[] { 3, 2, 1 },
            _ => new[] { 2, 3, 1 }, // Afternoon (mặc định)
        };
        var dto = new SaveDaySelectionsDto
        {
            Date = request.Date,
            Selections = request
                .MealIds.Select((id, index) => new SlotSelection
                {
                    MealId = id,
                    DeliverySlotId = index < slotMap.Length ? slotMap[index] : slotMap[0],
                })
                .ToList(),
        };

        try
        {
            await _menuService.SaveDaySelectionsAsync(UserId, sub.Id, dto);
            return new JsonResult(new { success = true });
        }
        catch (InvalidOperationException ex)
        {
            return new JsonResult(new { success = false, error = ex.Message });
        }
    }

    public class SaveDayRequestModel
    {
        public DateOnly Date { get; set; }
        public List<int> MealIds { get; set; } = [];
        public int SlotId { get; set; } = 1;
    }

    public class GenerateAiRequest
    {
        public DateOnly WeekStart { get; set; }
        public string? WeeklyNotes { get; set; }
    }

    public async Task<IActionResult> OnPostGenerateAiAsync([FromBody] GenerateAiRequest request)
    {
        var sub = await _subscriptionService.GetActiveSubscriptionAsync(UserId);
        if (sub == null)
            return new JsonResult(new { success = false, error = "No active subscription." });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var weekStart = request.WeekStart;

        var remainingRaw = await _menuService.GetRemainingDatesInWeekAsync(
            UserId,
            sub.Id,
            weekStart,
            today
        );
        var endDate = sub.EndDate ?? sub.StartDate.AddDays(sub.Plan?.DurationDays ?? 30);
        var remainingDates = remainingRaw
            .Where(d => d >= sub.StartDate && d <= endDate)
            .ToList();

        if (!remainingDates.Any())
        {
            return new JsonResult(
                new
                {
                    success = false,
                    error =
                        "Tất cả các ngày trong tuần này đã có thực đơn. Bạn có thể chỉnh sửa thủ công nếu muốn.",
                }
            );
        }

        var plan = await _aiMenuService.GenerateMenuAsync(
            UserId,
            remainingDates,
            string.IsNullOrWhiteSpace(request.WeeklyNotes) ? null : request.WeeklyNotes.Trim()
        );
        var orderedPlan = plan.OrderBy(p => p.day).ToList();

        for (var i = 0; i < remainingDates.Count && i < orderedPlan.Count; i++)
        {
            var date = remainingDates[i];
            var dayPlan = orderedPlan[i];

            if (dayPlan.meal_ids == null || dayPlan.meal_ids.Count == 0)
                continue;

            // Slot map dựa theo DeliveryTimeSlot của subscription
            var slotMap = sub.DeliveryTimeSlot switch
            {
                "Morning" => new[] { 1, 2, 3 },
                "Evening" => new[] { 3, 2, 1 },
                _ => new[] { 2, 3, 1 }, // Afternoon (mặc định)
            };
            var dto = new SaveDaySelectionsDto
            {
                Date = date,
                Selections = dayPlan
                    .meal_ids.Select((id, index) => new SlotSelection
                    {
                        MealId = id,
                        DeliverySlotId = index < slotMap.Length ? slotMap[index] : slotMap[0],
                    })
                    .ToList(),
            };

            await _menuService.SaveDaySelectionsAsync(UserId, sub.Id, dto);
        }

        return new JsonResult(
            new
            {
                success = true,
                plannedDays = remainingDates,
            }
        );
    }
}
