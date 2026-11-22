using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

// 1. Đăng ký SignalR và kho lưu trữ tạm trong bộ nhớ
builder.Services.AddSignalR();
builder.Services.AddSingleton<ChatStore>();

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new { service = "ChatService.Api", status = "running" }));

// --- CÁC REST API (QUẢN LÝ TÀI NGUYÊN) ---

app.MapGet("/api/conversations", (ChatStore store) => Results.Ok(store.GetAllConversations()));

app.MapGet("/api/conversations/{id:guid}", (Guid id, ChatStore store) =>
{
    var conv = store.GetConversation(id);
    return conv is null
        ? Results.NotFound(new ApiError("NOT_FOUND", "Không tìm thấy phiên chat."))
        : Results.Ok(conv);
});

app.MapPost("/api/conversations", (CreateConversationRequest request, ChatStore store) =>
{
    if (string.IsNullOrWhiteSpace(request.CustomerName))
        return Results.BadRequest(new ApiError("INVALID_DATA", "Tên khách hàng không được để trống."));

    var newConv = store.CreateConversation(request.CustomerName.Trim());
    return Results.Created($"/api/conversations/{newConv.Id}", newConv);
});

app.MapGet("/api/conversations/{id:guid}/messages", (Guid id, ChatStore store) =>
{
    if (store.GetConversation(id) is null)
        return Results.NotFound(new ApiError("NOT_FOUND", "Không tìm thấy phiên chat."));

    return Results.Ok(store.GetMessages(id));
});

// Kết hợp REST API với IHubContext để đẩy thông báo đóng phiên thời gian thực
app.MapPost("/api/conversations/{id:guid}/close", async (Guid id, ChatStore store, IHubContext<ChatHub> hubContext) =>
{
    var conv = store.GetConversation(id);
    if (conv is null)
        return Results.NotFound(new ApiError("NOT_FOUND", "Không tìm thấy phiên chat."));

    if (conv.Status == "Closed")
        return Results.BadRequest(new ApiError("ALREADY_CLOSED", "Phiên này đã được đóng trước đó."));

    var closedConv = store.UpdateStatus(id, "Closed")!;

    // Đẩy sự kiện kết thúc phiên tới đúng group của phiên chat
    await hubContext.Clients.Group(ChatHub.GetGroupName(id))
        .SendAsync("ConversationStatusChanged", id, "Closed", "Phiên hỗ trợ đã kết thúc.");

    return Results.Ok(closedConv);
});

// 2. Ánh xạ SignalR Hub
app.MapHub<ChatHub>("/hubs/chat");

app.Run();

// --- SIGNALR HUB ---
public class ChatHub(ChatStore store) : Hub
{
    public static string GetGroupName(Guid conversationId) => $"conversation:{conversationId}";

    public override async Task OnConnectedAsync()
    {
        Console.WriteLine($"[SignalR] Kết nối mới: {Context.ConnectionId[..8]}");
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        Console.WriteLine($"[SignalR] Ngắt kết nối: {Context.ConnectionId[..8]}");
        await base.OnDisconnectedAsync(exception);
    }

    // Tham gia nhóm theo từng phiên chat
    public async Task JoinConversation(Guid conversationId, string participantName, string role)
    {
        var conv = store.GetConversation(conversationId);
        if (conv is null)
        {
            await Clients.Caller.SendAsync("SystemMessage", "Phiên chat không tồn tại.");
            return;
        }

        var groupName = GetGroupName(conversationId);
        await Groups.AddToGroupAsync(Context.ConnectionId, groupName);

        await Clients.Group(groupName)
            .SendAsync("SystemMessage", $"[{role}] {participantName} đã tham gia phiên chat.");

        // Nếu Nhân viên (Agent) tham gia phiên đang Waiting -> chuyển trạng thái sang Active
        if (role.Equals("Agent", StringComparison.OrdinalIgnoreCase) && conv.Status == "Waiting")
        {
            store.UpdateStatus(conversationId, "Active", participantName);
            await Clients.Group(groupName)
                .SendAsync("ConversationStatusChanged", conversationId, "Active", $"Nhân viên {participantName} đã tiếp nhận phiên.");
        }
    }

    // Gửi và nhận tin nhắn thời gian thực trong nhóm
    public async Task SendMessage(Guid conversationId, string sender, string content)
    {
        var conv = store.GetConversation(conversationId);
        if (conv is null || conv.Status == "Closed")
        {
            await Clients.Caller.SendAsync("SystemMessage", "Không thể gửi tin nhắn: phiên không tồn tại hoặc đã đóng.");
            return;
        }

        var message = store.AddMessage(conversationId, sender, content);
        await Clients.Group(GetGroupName(conversationId))
            .SendAsync("ReceiveMessage", message);
    }
}

// --- KHO DỮ LIỆU TẠM TRONG BỘ NHỚ (THREAD-SAFE) ---
public class ChatStore
{
    private readonly object _lock = new();
    private readonly List<ConversationDto> _conversations = [];
    private readonly List<MessageDto> _messages = [];

    public List<ConversationDto> GetAllConversations()
    {
        lock (_lock) return [.. _conversations];
    }

    public ConversationDto? GetConversation(Guid id)
    {
        lock (_lock) return _conversations.FirstOrDefault(c => c.Id == id);
    }

    public ConversationDto CreateConversation(string customerName)
    {
        var conv = new ConversationDto(Guid.NewGuid(), customerName, null, "Waiting", DateTimeOffset.UtcNow);
        lock (_lock) _conversations.Add(conv);
        return conv;
    }

    public ConversationDto? UpdateStatus(Guid id, string status, string? agentName = null)
    {
        lock (_lock)
        {
            var index = _conversations.FindIndex(c => c.Id == id);
            if (index == -1) return null;

            var current = _conversations[index];
            var updated = current with
            {
                Status = status,
                AgentName = agentName ?? current.AgentName
            };
            _conversations[index] = updated;
            return updated;
        }
    }

    public MessageDto AddMessage(Guid conversationId, string sender, string content)
    {
        var msg = new MessageDto(Guid.NewGuid(), conversationId, sender, content, DateTimeOffset.UtcNow);
        lock (_lock) _messages.Add(msg);
        return msg;
    }

    public List<MessageDto> GetMessages(Guid conversationId)
    {
        lock (_lock) return _messages.Where(m => m.ConversationId == conversationId).ToList();
    }
}

// --- DTOs ---
public record ConversationDto(Guid Id, string CustomerName, string? AgentName, string Status, DateTimeOffset CreatedAt);
public record MessageDto(Guid Id, Guid ConversationId, string Sender, string Content, DateTimeOffset SentAt);
public record CreateConversationRequest(string CustomerName);
public record ApiError(string Code, string Message);