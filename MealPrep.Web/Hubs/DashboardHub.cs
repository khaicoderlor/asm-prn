using Microsoft.AspNetCore.SignalR;

namespace MealPrep.Web.Hubs;

/// <summary>
/// Real-time hub for admin dashboard KPI updates.
/// When orders/payments/subscriptions change, the dashboard
/// auto-refreshes without page reload.
/// </summary>
public class DashboardHub : Hub
{
    public async Task JoinAdminDashboard()
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, "AdminDashboard");
    }

    public async Task JoinUserDashboard(string userId)
    {
        await Groups.AddToGroupAsync(Context.ConnectionId, $"UserDashboard_{userId}");
    }
}
