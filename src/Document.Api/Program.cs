using System.Text.Json.Serialization;
using Document.ValidationGrpc;
using Grpc.Core;
using Microsoft.AspNetCore.SignalR;

var builder = WebApplication.CreateBuilder(args);

// Địa chỉ dịch vụ kiểm tra tài liệu bằng gRPC.
var validationServiceUrl = builder.Configuration["Grpc:ValidationServiceUrl"] ?? "http://localhost:5101";

builder.Services.AddSignalR();
builder.Services.AddGrpcClient<DocumentValidation.DocumentValidationClient>(options =>
{
    options.Address = new Uri(validationServiceUrl);
});

var app = builder.Build();

var documents = new List<DocumentEntity>
{
    new()
    {
        Id = Guid.NewGuid(),
        Title = "Quy trình phê duyệt tài liệu",
        CreatedBy = "system",
        CreatedAt = DateTime.UtcNow
    },
    new()
    {
        Id = Guid.NewGuid(),
        Title = "Biểu mẫu đề nghị phê duyệt",
        CreatedBy = "system",
        CreatedAt = DateTime.UtcNow
    }
};
var documentsLock = new object();

app.MapGet("/", () => Results.Ok(new
{
    service = "Document.Api",
    status = "running"
}));

app.MapGet("/documents", (string? status, string? reviewer) =>
{
    lock (documentsLock)
    {
        IEnumerable<DocumentEntity> query = documents;

        if (!string.IsNullOrWhiteSpace(status))
        {
            var statusFilter = status.Trim();
            query = query.Where(d => string.Equals(d.Status, statusFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(reviewer))
        {
            var reviewerFilter = reviewer.Trim();
            query = query.Where(d => string.Equals(d.Reviewer, reviewerFilter, StringComparison.OrdinalIgnoreCase));
        }

        return Results.Ok(query.Select(ToSummary).ToList());
    }
});

app.MapGet("/documents/{id:guid}", (Guid id) =>
{
    lock (documentsLock)
    {
        var document = documents.FirstOrDefault(d => d.Id == id);

        return document is null
            ? DocumentNotFound(id)
            : Results.Ok(ToDetail(document));
    }
});

app.MapPost("/documents", (DocumentRequest? request) =>
{
    var errors = new List<FieldError>();

    if (string.IsNullOrWhiteSpace(request?.Title))
    {
        errors.Add(new FieldError("title", "title là bắt buộc và không được để trống."));
    }

    if (string.IsNullOrWhiteSpace(request?.CreatedBy))
    {
        errors.Add(new FieldError("createdBy", "createdBy là bắt buộc và không được để trống."));
    }

    if (errors.Count > 0)
    {
        return Results.BadRequest(new ErrorResponse(
            "INVALID_DOCUMENT",
            "Dữ liệu tài liệu không hợp lệ.",
            errors));
    }

    var document = new DocumentEntity
    {
        Id = Guid.NewGuid(),
        Title = request!.Title!.Trim(),
        CreatedBy = request.CreatedBy!.Trim(),
        CreatedAt = DateTime.UtcNow
    };

    lock (documentsLock)
    {
        documents.Add(document);
    }

    return Results.Created($"/documents/{document.Id}", ToSummary(document));
});

app.MapPost("/documents/{id:guid}/submit", async (
    Guid id,
    SubmitRequest? request,
    IHubContext<DocumentHub> hubContext,
    DocumentValidation.DocumentValidationClient validationClient,
    HttpContext httpContext) =>
{
    string title;
    string createdBy;
    string status;
    string reviewerInput;

    // Đọc dữ liệu cần thiết trong lock, sau đó gọi gRPC bên ngoài lock.
    lock (documentsLock)
    {
        var document = documents.FirstOrDefault(d => d.Id == id);
        if (document is null)
        {
            return DocumentNotFound(id);
        }

        if (document.Status != Statuses.Draft)
        {
            return InvalidTransition(document, "submit");
        }

        title = document.Title;
        createdBy = document.CreatedBy;
        status = document.Status;
        reviewerInput = request?.Reviewer ?? string.Empty;
    }

    var validationRequest = new ValidateDocumentRequest
    {
        DocumentId = id.ToString(),
        Title = title,
        CreatedBy = createdBy,
        Reviewer = reviewerInput,
        Status = status
    };

    ValidateDocumentReply validationReply;

    try
    {
        // Deadline 5 giây và hủy theo yêu cầu của Client.
        validationReply = await validationClient.ValidateDocumentAsync(
            validationRequest,
            deadline: DateTime.UtcNow.AddSeconds(5),
            cancellationToken: httpContext.RequestAborted);
    }
    catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable)
    {
        app.Logger.LogError(ex, "Dịch vụ kiểm tra tài liệu không khả dụng khi gửi duyệt tài liệu {DocumentId}.", id);
        return Results.Json(
            new ErrorResponse("VALIDATION_SERVICE_UNAVAILABLE", "Dịch vụ kiểm tra tài liệu hiện không khả dụng."),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
    catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded)
    {
        app.Logger.LogError(ex, "Quá thời gian chờ kiểm tra tài liệu {DocumentId}.", id);
        return Results.Json(
            new ErrorResponse("VALIDATION_TIMEOUT", "Quá thời gian chờ kiểm tra tài liệu."),
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && httpContext.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogInformation("Yêu cầu gửi duyệt tài liệu {DocumentId} đã bị Client hủy.", id);
        return Results.StatusCode(499);
    }
    catch (OperationCanceledException) when (httpContext.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogInformation("Yêu cầu gửi duyệt tài liệu {DocumentId} đã bị Client hủy.", id);
        return Results.StatusCode(499);
    }
    catch (RpcException ex)
    {
        app.Logger.LogError(ex, "Lỗi gRPC khi kiểm tra tài liệu {DocumentId}: {StatusCode}.", id, ex.StatusCode);
        return Results.Json(
            new ErrorResponse("VALIDATION_SERVICE_UNAVAILABLE", "Dịch vụ kiểm tra tài liệu hiện không khả dụng."),
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    if (!validationReply.IsValid)
    {
        // Reviewer không hợp lệ: giữ mã INVALID_REVIEWER và lỗi theo trường như tuần 2.
        if (string.IsNullOrWhiteSpace(reviewerInput))
        {
            return Results.BadRequest(new ErrorResponse(
                "INVALID_REVIEWER",
                validationReply.Message,
                new[] { new FieldError("reviewer", validationReply.Message) }));
        }

        return Results.BadRequest(new ErrorResponse("INVALID_DOCUMENT", validationReply.Message));
    }

    DocumentDetailResponse detail;
    DocumentStatusChangedMessage message;

    // Vào lại lock và kiểm tra lại trạng thái trước khi cập nhật.
    lock (documentsLock)
    {
        var document = documents.FirstOrDefault(d => d.Id == id);
        if (document is null)
        {
            return DocumentNotFound(id);
        }

        if (document.Status != Statuses.Draft)
        {
            return InvalidTransition(document, "submit");
        }

        var previousStatus = document.Status;
        document.Status = Statuses.Submitted;
        document.Reviewer = reviewerInput.Trim();

        var entry = new HistoryEntry(
            "submit",
            previousStatus,
            document.Status,
            document.CreatedBy,
            DateTime.UtcNow);
        document.History.Add(entry);

        detail = ToDetail(document);
        message = ToStatusMessage(document.Id, entry);
    }

    await PublishStatusChangedAsync(hubContext, message);

    return Results.Ok(detail);
});

app.MapPost("/documents/{id:guid}/approve", (Guid id, IHubContext<DocumentHub> hubContext) =>
    TransitionAsync(id, "approve", Statuses.Approved, hubContext));

app.MapPost("/documents/{id:guid}/reject", (Guid id, IHubContext<DocumentHub> hubContext) =>
    TransitionAsync(id, "reject", Statuses.Rejected, hubContext));

app.MapPost("/graphql", (GraphqlRequest? request) =>
{
    if (request is null)
    {
        return Results.BadRequest(new
        {
            errors = new[] { new GraphqlError("Dữ liệu yêu cầu GraphQL không hợp lệ.") }
        });
    }

    // Dùng chung danh sách tài liệu trong bộ nhớ và lock với REST API.
    lock (documentsLock)
    {
        var result = SimpleGraphqlExecutor.Execute(request.Query, documents);

        return result.IsSuccess
            ? Results.Ok(new { data = result.Data })
            : Results.BadRequest(new { errors = result.Errors });
    }
});

app.MapHub<DocumentHub>("/hubs/documents");

app.Run();

async Task<IResult> TransitionAsync(
    Guid id,
    string action,
    string targetStatus,
    IHubContext<DocumentHub> hubContext)
{
    DocumentDetailResponse detail;
    DocumentStatusChangedMessage message;

    lock (documentsLock)
    {
        var document = documents.FirstOrDefault(d => d.Id == id);
        if (document is null)
        {
            return DocumentNotFound(id);
        }

        if (document.Status != Statuses.Submitted)
        {
            return InvalidTransition(document, action);
        }

        var previousStatus = document.Status;
        document.Status = targetStatus;

        var entry = new HistoryEntry(
            action,
            previousStatus,
            targetStatus,
            document.Reviewer!,
            DateTime.UtcNow);
        document.History.Add(entry);

        detail = ToDetail(document);
        message = ToStatusMessage(document.Id, entry);
    }

    await PublishStatusChangedAsync(hubContext, message);

    return Results.Ok(detail);
}

async Task PublishStatusChangedAsync(
    IHubContext<DocumentHub> hubContext,
    DocumentStatusChangedMessage message)
{
    try
    {
        await hubContext.Clients
            .Group(DocumentGroups.For(message.DocumentId))
            .SendAsync("DocumentStatusChanged", message);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(
            ex,
            "Không gửi được sự kiện DocumentStatusChanged cho tài liệu {DocumentId}.",
            message.DocumentId);
    }
}

static DocumentStatusChangedMessage ToStatusMessage(Guid documentId, HistoryEntry entry) =>
    new(documentId, entry.Action, entry.FromStatus, entry.ToStatus, entry.Actor, entry.Timestamp);

static IResult DocumentNotFound(Guid id) =>
    Results.NotFound(new ErrorResponse(
        "DOCUMENT_NOT_FOUND",
        $"Không tìm thấy tài liệu với id {id}."));

static IResult InvalidTransition(DocumentEntity document, string action)
{
    var requiredStatus = action == "submit" ? Statuses.Draft : Statuses.Submitted;

    return Results.Conflict(new ErrorResponse(
        "INVALID_STATUS_TRANSITION",
        $"Không thể thực hiện '{action}' với tài liệu đang ở trạng thái '{document.Status}'. " +
        $"Thao tác này chỉ cho phép khi tài liệu ở trạng thái '{requiredStatus}'."));
}

static DocumentSummaryResponse ToSummary(DocumentEntity document) =>
    new(document.Id, document.Title, document.CreatedBy, document.Status, document.CreatedAt);

static DocumentDetailResponse ToDetail(DocumentEntity document) =>
    new(
        document.Id,
        document.Title,
        document.CreatedBy,
        document.Status,
        document.CreatedAt,
        document.Reviewer,
        document.History.ToList());

record DocumentRequest(string? Title, string? CreatedBy);

record SubmitRequest(string? Reviewer);

record DocumentSummaryResponse(Guid Id, string Title, string CreatedBy, string Status, DateTime CreatedAt);

record DocumentDetailResponse(
    Guid Id,
    string Title,
    string CreatedBy,
    string Status,
    DateTime CreatedAt,
    string? Reviewer,
    IReadOnlyList<HistoryEntry> History);

record HistoryEntry(string Action, string FromStatus, string ToStatus, string Actor, DateTime Timestamp);

record DocumentStatusChangedMessage(
    Guid DocumentId,
    string Action,
    string FromStatus,
    string ToStatus,
    string Actor,
    DateTime Timestamp);

record ErrorResponse(
    string Code,
    string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<FieldError>? Errors = null);

record FieldError(string Field, string Message);

static class Statuses
{
    public const string Draft = "Draft";
    public const string Submitted = "Submitted";
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

public static class DocumentGroups
{
    public static string For(Guid documentId) => $"document:{documentId:N}";
}

public sealed class DocumentHub : Hub
{
    public Task WatchDocument(Guid documentId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, DocumentGroups.For(documentId));
}

sealed class DocumentEntity
{
    public Guid Id { get; init; }

    public string Title { get; init; } = string.Empty;

    public string CreatedBy { get; init; } = string.Empty;

    public string Status { get; set; } = Statuses.Draft;

    public DateTime CreatedAt { get; init; }

    public string? Reviewer { get; set; }

    public List<HistoryEntry> History { get; } = [];
}
