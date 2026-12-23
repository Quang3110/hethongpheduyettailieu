using Document.ValidationGrpcService.Services;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

// Đăng ký dịch vụ gRPC.
builder.Services.AddGrpc();

// Cấu hình Kestrel lắng nghe HTTP/2 (không TLS) tại cổng 5101.
builder.WebHost.ConfigureKestrel(options =>
{
    options.ListenLocalhost(5101, listenOptions =>
    {
        listenOptions.Protocols = HttpProtocols.Http2;
    });
});

var app = builder.Build();

// Ánh xạ service gRPC khung.
app.MapGrpcService<DocumentValidationService>();

// Route đơn giản để kiểm tra tiến trình đang chạy (gọi bằng HTTP/2 prior knowledge).
app.MapGet("/", () => "Document.ValidationGrpcService đang chạy tại cổng 5101 (HTTP/2).");

app.Run();
