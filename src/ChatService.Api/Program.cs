using System.Text.RegularExpressions;
using ChatSupportSystem.Grpc;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

// 1. Đăng ký SignalR, kho lưu trữ tạm và bộ thực thi GraphQL
builder.Services.AddSignalR();
builder.Services.AddSingleton<ChatStore>();
builder.Services.AddSingleton<SimpleGraphqlExecutor>();

// 2. Đăng ký gRPC Channel (tái sử dụng channel HTTP/2) và gRPC Client nội bộ
var grpcAddress = builder.Configuration["GrpcServices:RoutingUrl"] ?? "http://localhost:5201";
builder.Services.AddSingleton(_ => GrpcChannel.ForAddress(grpcAddress));
builder.Services.AddSingleton(sp => new SupportRouting.SupportRoutingClient(sp.GetRequiredService<GrpcChannel>()));

var app = builder.Build();

app.MapGet("/", () => Results.Ok(new { service = "ChatService.Api", status = "running" }));

// --- CÁC REST API (QUẢN LÝ TÀI NGUYÊN CỐT LÕI) ---

app.MapGet("/api/conversations", (ChatStore store) => Results.Ok(store.GetAllConversations()));

app.MapGet("/api/conversations/{id:guid}", (Guid id, ChatStore store) =>
{
    var conv = store.GetConversation(id);
    return conv is null
        ? Results.NotFound(new ApiError("NOT_FOUND", "Không tìm thấy phiên chat."))
        : Results.Ok(conv);
});

// Kết hợp REST + gRPC nội bộ: Tạo phiên mới và gọi gRPC để phân công nhân viên
app.MapPost("/api/conversations", async (
    CreateConversationRequest request,
    ChatStore store,
    SupportRouting.SupportRoutingClient routingClient,
    CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.CustomerName))
        return Results.BadRequest(new ApiError("INVALID_DATA", "Tên khách hàng không được để trống."));

    var newConv = store.CreateConversation(request.CustomerName.Trim());

    try
    {
        var grpcReply = await routingClient.AssignAgentAsync(
            new AssignAgentRequest
            {
                ConversationId = newConv.Id.ToString(),
                CustomerName = newConv.CustomerName
            },
            deadline: DateTime.UtcNow.AddSeconds(3),
            cancellationToken: cancellationToken);

        newConv = store.UpdateStatus(newConv.Id, "Active", grpcReply.AssignedAgent)!;
        store.AddMessage(newConv.Id, $"Hệ thống ({grpcReply.Priority})", grpcReply.AutoGreeting);
        Console.WriteLine($"[REST -> gRPC] Phân công thành công: {grpcReply.AssignedAgent}");
    }
    catch (RpcException ex)
    {
        Console.WriteLine($"[Cảnh báo gRPC] Không thể gọi SupportRouting ({ex.StatusCode}): {ex.Status.Detail}. Phiên giữ trạng thái Waiting.");
    }

    return Results.Created($"/api/conversations/{newConv.Id}", newConv);
});

app.MapGet("/api/conversations/{id:guid}/messages", (Guid id, ChatStore store) =>
{
    if (store.GetConversation(id) is null)
        return Results.NotFound(new ApiError("NOT_FOUND", "Không tìm thấy phiên chat."));

    return Results.Ok(store.GetMessages(id));
});

app.MapPost("/api/conversations/{id:guid}/close", async (Guid id, ChatStore store, IHubContext<ChatHub> hubContext) =>
{
    var conv = store.GetConversation(id);
    if (conv is null)
        return Results.NotFound(new ApiError("NOT_FOUND", "Không tìm thấy phiên chat."));

    if (conv.Status == "Closed")
        return Results.BadRequest(new ApiError("ALREADY_CLOSED", "Phiên này đã được đóng trước đó."));

    var closedConv = store.UpdateStatus(id, "Closed")!;

    await hubContext.Clients.Group(ChatHub.GetGroupName(id))
        .SendAsync("ConversationStatusChanged", id, "Closed", "Phiên hỗ trợ đã kết thúc.");

    return Results.Ok(closedConv);
});

// --- GRAPHQL ENDPOINT ---
app.MapPost("/graphql", (GraphqlRequest request, SimpleGraphqlExecutor executor) =>
{
    var result = executor.Execute(request.Query);
    return result.Success
        ? Results.Ok(new { data = result.Data })
        : Results.BadRequest(new { errors = result.Errors });
});

// --- SIGNALR HUB ---
app.MapHub<ChatHub>("/hubs/chat");

app.Run();

// --- SIMPLE GRAPHQL EXECUTOR ---
public class SimpleGraphqlExecutor(ChatStore store)
{
    private static readonly HashSet<string> SupportedFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "customerName", "agentName", "status", "createdAt", "messageCount"
    };

    public (bool Success, object? Data, object? Errors) Execute(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return (false, null, new[] { new { message = "Truy vấn GraphQL không được để trống." } });

        var match = Regex.Match(query, @"conversations\s*\{([^}]+)\}", RegexOptions.Singleline);
        if (!match.Success)
            return (false, null, new[] { new { message = "Cú pháp chưa hỗ trợ. Ví dụ hợp lệ: { conversations { id customerName status } }" } });

        var requestedFields = match.Groups[1].Value
            .Split([' ', '\r', '\n', '\t', ','], StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (requestedFields.Count == 0)
            return (false, null, new[] { new { message = "Phải chọn ít nhất một trường dữ liệu." } });

        var invalidFields = requestedFields.Where(f => !SupportedFields.Contains(f)).ToList();
        if (invalidFields.Count > 0)
            return (false, null, new[] { new { message = $"Trường không được hỗ trợ trong schema: {string.Join(", ", invalidFields)}" } });

        var conversations = store.GetAllConversations();
        var shapedList = conversations.Select(conv =>
        {
            var item = new Dictionary<string, object?>();
            foreach (var field in requestedFields)
            {
                var key = SupportedFields.First(sf => sf.Equals(field, StringComparison.OrdinalIgnoreCase));
                item[key] = key switch
                {
                    "id" => conv.Id,
                    "customerName" => conv.CustomerName,
                    "agentName" => conv.AgentName,
                    "status" => conv.Status,
                    "createdAt" => conv.CreatedAt,
                    "messageCount" => store.GetMessages(conv.Id).Count,
                    _ => null
                };
            }
            return item;
        }).ToList();

        return (true, new { conversations = shapedList }, null);
    }
}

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

        if (role.Equals("Agent", StringComparison.OrdinalIgnoreCase) && conv.Status == "Waiting")
        {
            store.UpdateStatus(conversationId, "Active", participantName);
            await Clients.Group(groupName)
                .SendAsync("ConversationStatusChanged", conversationId, "Active", $"Nhân viên {participantName} đã tiếp nhận phiên.");
        }
    }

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

// --- KHO DỮ LIỆU TẠM TRONG BỘ NHỚ ---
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
public record GraphqlRequest(string? Query);
public record ApiError(string Code, string Message);