using ChatSupportSystem.Grpc;
using Grpc.Core;

namespace SupportRouting.GrpcService.Services;

public class SupportRoutingServiceImpl : ChatSupportSystem.Grpc.SupportRouting.SupportRoutingBase
{
    private static readonly string[] Agents = ["NV Minh Anh", "NV Hoàng Nam", "NV Thu Hà"];
    private static int _counter = 0;

    public override Task<AssignAgentReply> AssignAgent(AssignAgentRequest request, ServerCallContext context)
    {
        if (string.IsNullOrWhiteSpace(request.CustomerName))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Tên khách hàng không hợp lệ."));
        }

        var index = Interlocked.Increment(ref _counter) % Agents.Length;
        var selectedAgent = Agents[index];

        var isVip = request.CustomerName.Contains("VIP", StringComparison.OrdinalIgnoreCase);
        var priority = isVip ? "High" : "Normal";
        var greeting = $"Xin chào {request.CustomerName}, {selectedAgent} đã được hệ thống gRPC phân công hỗ trợ bạn!";

        Console.WriteLine($"[gRPC Server] Đã phân công '{selectedAgent}' (Ưu tiên: {priority}) cho phiên {request.ConversationId}");

        return Task.FromResult(new AssignAgentReply
        {
            AssignedAgent = selectedAgent,
            Priority = priority,
            AutoGreeting = greeting
        });
    }
}