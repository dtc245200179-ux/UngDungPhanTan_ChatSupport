using SupportRouting.GrpcService.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddGrpc();

var app = builder.Build();

app.MapGrpcService<SupportRoutingServiceImpl>();
app.MapGet("/", () => "SupportRouting.GrpcService đang chạy trên HTTP/2 (gRPC).");

app.Run();