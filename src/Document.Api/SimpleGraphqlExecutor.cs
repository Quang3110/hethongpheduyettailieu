using System.Text.RegularExpressions;

// DTO nhận yêu cầu GraphQL từ Client.
public sealed record GraphqlRequest(string? Query);

public sealed record GraphqlError(string Message);

// Kết quả thực thi một truy vấn GraphQL đơn giản.
internal sealed class GraphqlExecutionResult
{
    public object? Data { get; private init; }

    public IReadOnlyList<GraphqlError> Errors { get; private init; } = [];

    public bool IsSuccess => Errors.Count == 0;

    public static GraphqlExecutionResult Success(object data) => new() { Data = data };

    public static GraphqlExecutionResult Failure(params string[] messages) =>
        new() { Errors = messages.Select(message => new GraphqlError(message)).ToList() };
}

// SimpleGraphqlExecutor theo hướng dẫn chương 4: xử lý chuỗi + Regex, không dùng thư viện GraphQL.
// Chỉ hỗ trợ truy vấn dạng: { documents { id title status } }
internal static class SimpleGraphqlExecutor
{
    private static readonly string[] AllowedFields =
    [
        "id",
        "title",
        "createdBy",
        "status",
        "reviewer",
        "createdAt"
    ];

    // Chấp nhận dạng rút gọn "{ documents { ... } }" hoặc "query [Tên] { documents { ... } }".
    private static readonly Regex QueryPattern = new(
        @"^\s*(?:query\s+(?:[_A-Za-z][_0-9A-Za-z]*\s*)?)?\{\s*([_A-Za-z][_0-9A-Za-z]*)\s*\{\s*([^{}]*?)\s*\}\s*\}\s*$",
        RegexOptions.Singleline | RegexOptions.Compiled);

    public static GraphqlExecutionResult Execute(string? query, IReadOnlyList<DocumentEntity> documents)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return GraphqlExecutionResult.Failure("Query không được để trống.");
        }

        var match = QueryPattern.Match(query);
        if (!match.Success)
        {
            return GraphqlExecutionResult.Failure(
                "Query sai cú pháp. Chỉ hỗ trợ truy vấn dạng: { documents { id title status } }.");
        }

        var resourceName = match.Groups[1].Value;
        if (resourceName != "documents")
        {
            return GraphqlExecutionResult.Failure(
                $"Truy vấn tài nguyên '{resourceName}' không được hỗ trợ. Chỉ hỗ trợ tài nguyên 'documents'.");
        }

        // Tách các trường được yêu cầu (bỏ qua khoảng trắng, xuống dòng và dấu phẩy).
        var requestedFields = Regex.Split(match.Groups[2].Value, @"[\s,]+")
            .Where(field => field.Length > 0)
            .ToList();

        if (requestedFields.Count == 0)
        {
            return GraphqlExecutionResult.Failure("Query phải chọn ít nhất một trường dữ liệu.");
        }

        var unknownFields = requestedFields
            .Where(field => !AllowedFields.Contains(field, StringComparer.Ordinal))
            .Distinct()
            .ToList();

        if (unknownFields.Count > 0)
        {
            return GraphqlExecutionResult.Failure(
                unknownFields.Select(field => $"Trường {field} không được hỗ trợ.").ToArray());
        }

        var selectedFields = requestedFields.Distinct().ToList();
        var rows = new List<Dictionary<string, object?>>();

        foreach (var document in documents)
        {
            // Chỉ đưa vào kết quả đúng các trường Client đã chọn.
            var row = new Dictionary<string, object?>();
            foreach (var field in selectedFields)
            {
                row[field] = field switch
                {
                    "id" => document.Id,
                    "title" => document.Title,
                    "createdBy" => document.CreatedBy,
                    "status" => document.Status,
                    "reviewer" => document.Reviewer,
                    "createdAt" => document.CreatedAt,
                    _ => null
                };
            }

            rows.Add(row);
        }

        var data = new Dictionary<string, object?> { ["documents"] = rows };
        return GraphqlExecutionResult.Success(data);
    }
}
