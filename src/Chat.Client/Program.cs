using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.SignalR.Client;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.InputEncoding = System.Text.Encoding.UTF8;

var apiBaseUrl = args.Length > 0 ? args[0] : "http://localhost:5111";
using var http = new HttpClient { BaseAddress = new Uri(apiBaseUrl) };

Console.WriteLine("=== HỆ THỐNG CHAT HỖ TRỢ TRỰC TUYẾN ===");
Console.Write("Chọn vai trò (1 = Khách hàng, 2 = Nhân viên): ");
var roleChoice = Console.ReadLine()?.Trim();
var role = roleChoice == "2" ? "Agent" : "Customer";

Console.Write($"Nhập tên của bạn ({role}): ");
var userName = Console.ReadLine()?.Trim();
if (string.IsNullOrWhiteSpace(userName)) userName = role == "Agent" ? "NV Tư Vấn" : "Khách hàng";

Guid conversationId;

if (role == "Customer")
{
    // Khách hàng tạo phiên mới qua REST API
    var res = await http.PostAsJsonAsync("/api/conversations", new CreateConversationRequest(userName));
    if (res.StatusCode != HttpStatusCode.Created)
    {
        var err = await res.Content.ReadFromJsonAsync<ApiError>();
        Console.WriteLine($"[Lỗi REST] {err?.Code}: {err?.Message}");
        return;
    }

    var created = await res.Content.ReadFromJsonAsync<ConversationDto>();
    conversationId = created!.Id;
    Console.WriteLine($"[REST] Đã tạo phiên hỗ trợ: {conversationId} | Trạng thái: {created.Status}");
}
else
{
    // Nhân viên lấy danh sách phiên qua REST API để chọn tham gia
    var list = await http.GetFromJsonAsync<List<ConversationDto>>("/api/conversations") ?? [];
    var openList = list.Where(c => c.Status != "Closed").ToList();

    if (openList.Count == 0)
    {
        Console.WriteLine("Hiện không có phiên chat nào đang mở.");
        return;
    }

    Console.WriteLine("\nDanh sách phiên đang mở:");
    for (int i = 0; i < openList.Count; i++)
    {
        Console.WriteLine($"  [{i + 1}] {openList[i].Id} | Khách: {openList[i].CustomerName} | Trạng thái: {openList[i].Status}");
    }

    Console.Write("Chọn số thứ tự phiên muốn tham gia: ");
    if (!int.TryParse(Console.ReadLine(), out int idx) || idx < 1 || idx > openList.Count)
    {
        Console.WriteLine("Lựa chọn không hợp lệ.");
        return;
    }

    conversationId = openList[idx - 1].Id;
}

// 1. Tạo kết nối SignalR kèm cơ chế tự kết nối lại
await using var connection = new HubConnectionBuilder()
    .WithUrl($"{apiBaseUrl}/hubs/chat")
    .WithAutomaticReconnect()
    .Build();

// 2. Đăng ký các handler nhận sự kiện TRƯỚC khi StartAsync
connection.On<MessageDto>("ReceiveMessage", msg =>
{
    Console.WriteLine($"[{msg.SentAt.ToLocalTime():HH:mm:ss}] {msg.Sender}: {msg.Content}");
});

connection.On<string>("SystemMessage", text =>
{
    Console.WriteLine($"[Hệ thống] {text}");
});

connection.On<Guid, string, string>("ConversationStatusChanged", (id, status, note) =>
{
    Console.WriteLine($"[Trạng thái phiên -> {status}] {note}");
});

// 3. Xử lý vòng đời kết nối (Reconnecting, Reconnected, Closed)
connection.Reconnecting += error =>
{
    Console.WriteLine("[SignalR] Mất kết nối! Đang thử kết nối lại...");
    return Task.CompletedTask;
};

connection.Reconnected += async _ =>
{
    Console.WriteLine("[SignalR] Đã kết nối lại! Đang tham gia lại nhóm và đồng bộ trạng thái...");
    await connection.InvokeAsync("JoinConversation", conversationId, userName, role);
    var latest = await http.GetFromJsonAsync<ConversationDto>($"/api/conversations/{conversationId}");
    Console.WriteLine($"[REST Đồng bộ] Trạng thái hiện tại: {latest?.Status}");
};

connection.Closed += error =>
{
    Console.WriteLine("[SignalR] Kết nối đã đóng hẳn.");
    return Task.CompletedTask;
};

// 4. Mở kết nối SignalR và tham gia vào Group của phiên chat
await connection.StartAsync();
Console.WriteLine("[SignalR] Đã kết nối tới Hub.");
await connection.InvokeAsync("JoinConversation", conversationId, userName, role);

Console.WriteLine("\n--- Bắt đầu chat (gõ '/close' để đóng phiên, gõ '/exit' để thoát) ---");

while (true)
{
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input)) continue;

    if (input.Equals("/exit", StringComparison.OrdinalIgnoreCase))
        break;

    if (input.Equals("/close", StringComparison.OrdinalIgnoreCase))
    {
        var closeRes = await http.PostAsync($"/api/conversations/{conversationId}/close", null);
        if (!closeRes.IsSuccessStatusCode)
        {
            var err = await closeRes.Content.ReadFromJsonAsync<ApiError>();
            Console.WriteLine($"[Lỗi đóng phiên] {err?.Code}: {err?.Message}");
        }
        continue;
    }

    await connection.InvokeAsync("SendMessage", conversationId, $"{userName} ({role})", input);
}

// --- DTOs ---
public record ConversationDto(Guid Id, string CustomerName, string? AgentName, string Status, DateTimeOffset CreatedAt);
public record MessageDto(Guid Id, Guid ConversationId, string Sender, string Content, DateTimeOffset SentAt);
public record CreateConversationRequest(string CustomerName);
public record ApiError(string Code, string Message);