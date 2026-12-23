using Document.ValidationGrpc;
using Grpc.Core;

namespace Document.ValidationGrpcService.Services;

// Kiểm tra tính hợp lệ của tài liệu trước khi gửi duyệt theo validation.proto.
public class DocumentValidationService(ILogger<DocumentValidationService> logger)
    : DocumentValidation.DocumentValidationBase
{
    public override Task<ValidateDocumentReply> ValidateDocument(
        ValidateDocumentRequest request,
        ServerCallContext context)
    {
        // Hủy yêu cầu nếu Client đã ngắt kết nối.
        context.CancellationToken.ThrowIfCancellationRequested();

        ValidateDocumentReply reply;

        if (!Guid.TryParse(request.DocumentId, out var documentId) || documentId == Guid.Empty)
        {
            reply = Invalid("Mã tài liệu không hợp lệ.");
        }
        else if (string.IsNullOrWhiteSpace(request.Title))
        {
            reply = Invalid("Tiêu đề tài liệu không được để trống.");
        }
        else if (string.IsNullOrWhiteSpace(request.CreatedBy))
        {
            reply = Invalid("Người tạo tài liệu không được để trống.");
        }
        else if (string.IsNullOrWhiteSpace(request.Reviewer))
        {
            reply = Invalid("Người phê duyệt không được để trống.");
        }
        else if (request.Status != "Draft")
        {
            reply = Invalid("Chỉ tài liệu ở trạng thái Draft mới được gửi duyệt.");
        }
        else
        {
            reply = new ValidateDocumentReply
            {
                IsValid = true,
                Message = "Tài liệu hợp lệ, có thể gửi duyệt."
            };
        }

        logger.LogInformation(
            "Kiểm tra tài liệu {DocumentId}: IsValid={IsValid}, Message={Message}",
            request.DocumentId,
            reply.IsValid,
            reply.Message);

        return Task.FromResult(reply);
    }

    private static ValidateDocumentReply Invalid(string message) =>
        new() { IsValid = false, Message = message };
}
