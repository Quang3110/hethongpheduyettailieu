using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;

var apiUrl = args.Length > 0 ? args[0] : "http://localhost:5000";

if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var baseUri) ||
    (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
{
    Console.Error.WriteLine($"Địa chỉ API không hợp lệ: {apiUrl}");
    return 1;
}

using var httpClient = new HttpClient
{
    BaseAddress = new Uri(apiUrl.TrimEnd('/') + "/"),
    Timeout = TimeSpan.FromSeconds(10)
};

try
{
    Console.WriteLine($"API: {apiUrl}");
    Console.WriteLine();

    // Truy vấn 1: danh sách tài liệu cơ bản.
    Console.WriteLine("=== TRUY VẤN 1: DANH SÁCH TÀI LIỆU CƠ BẢN ===");
    var query1 = """
        {
          documents {
            id
            title
            status
          }
        }
        """;

    var (status1, body1) = await SendGraphqlQueryAsync(query1);
    Console.WriteLine($"HTTP {(int)status1} {status1}");

    if (status1 != HttpStatusCode.OK)
    {
        throw new DemoException($"Truy vấn 1: mong đợi HTTP 200 nhưng nhận {(int)status1}. Body: {body1}");
    }

    using (var json1 = JsonDocument.Parse(body1))
    {
        var documents = json1.RootElement.GetProperty("data").GetProperty("documents");

        foreach (var document in documents.EnumerateArray())
        {
            EnsureFields(document, ["id", "title", "status"], "Truy vấn 1");

            Console.WriteLine($"  - Mã tài liệu: {document.GetProperty("id").GetString()}");
            Console.WriteLine($"    Tiêu đề: {document.GetProperty("title").GetString()}");
            Console.WriteLine($"    Trạng thái: {document.GetProperty("status").GetString()}");
        }
    }

    Console.WriteLine();

    // Truy vấn 2: thông tin phục vụ theo dõi phê duyệt.
    Console.WriteLine("=== TRUY VẤN 2: THÔNG TIN THEO DÕI PHÊ DUYỆT ===");
    var query2 = """
        {
          documents {
            title
            createdBy
            reviewer
            status
            createdAt
          }
        }
        """;

    var (status2, body2) = await SendGraphqlQueryAsync(query2);
    Console.WriteLine($"HTTP {(int)status2} {status2}");

    if (status2 != HttpStatusCode.OK)
    {
        throw new DemoException($"Truy vấn 2: mong đợi HTTP 200 nhưng nhận {(int)status2}. Body: {body2}");
    }

    using (var json2 = JsonDocument.Parse(body2))
    {
        var documents = json2.RootElement.GetProperty("data").GetProperty("documents");

        foreach (var document in documents.EnumerateArray())
        {
            EnsureFields(document, ["title", "createdBy", "reviewer", "status", "createdAt"], "Truy vấn 2");

            var reviewer = document.GetProperty("reviewer").ValueKind == JsonValueKind.Null
                ? "Chưa phân công"
                : document.GetProperty("reviewer").GetString();

            Console.WriteLine($"  - Tiêu đề: {document.GetProperty("title").GetString()}");
            Console.WriteLine($"    Người tạo: {document.GetProperty("createdBy").GetString()}");
            Console.WriteLine($"    Người phê duyệt: {reviewer}");
            Console.WriteLine($"    Trạng thái: {document.GetProperty("status").GetString()}");
            Console.WriteLine($"    Thời gian tạo: {document.GetProperty("createdAt").GetString()}");
        }
    }

    Console.WriteLine();

    // Truy vấn 3: trường không hợp lệ, mong đợi HTTP 400 kèm thông báo lỗi.
    Console.WriteLine("=== TRUY VẤN 3: TRƯỜNG KHÔNG HỢP LỆ ===");
    var query3 = """
        {
          documents {
            title
            unknownField
          }
        }
        """;

    var (status3, body3) = await SendGraphqlQueryAsync(query3);
    Console.WriteLine($"HTTP {(int)status3} {status3}");

    if (status3 != HttpStatusCode.BadRequest)
    {
        throw new DemoException($"Truy vấn 3: mong đợi HTTP 400 nhưng nhận {(int)status3}. Body: {body3}");
    }

    using (var json3 = JsonDocument.Parse(body3))
    {
        if (!json3.RootElement.TryGetProperty("errors", out var errors) ||
            errors.ValueKind != JsonValueKind.Array ||
            errors.GetArrayLength() == 0)
        {
            throw new DemoException($"Truy vấn 3: phản hồi 400 không có danh sách errors. Body: {body3}");
        }

        foreach (var error in errors.EnumerateArray())
        {
            Console.WriteLine($"  Lỗi GraphQL: {error.GetProperty("message").GetString()}");
        }
    }

    Console.WriteLine();
    Console.WriteLine("=== HOÀN TẤT: CẢ BA TRUY VẤN ĐÚNG MONG ĐỢI ===");
    return 0;
}
catch (DemoException ex)
{
    Console.Error.WriteLine();
    Console.Error.WriteLine($"LỖI: {ex.Message}");
    return 1;
}
catch (HttpRequestException ex)
{
    Console.Error.WriteLine(
        $"Không kết nối được API tại {apiUrl}. Hãy kiểm tra API đã chạy và địa chỉ có đúng không. Chi tiết: {ex.Message}");
    return 1;
}
catch (TaskCanceledException)
{
    Console.Error.WriteLine($"Yêu cầu tới API tại {apiUrl} đã quá thời gian chờ.");
    return 1;
}
catch (JsonException ex)
{
    Console.Error.WriteLine($"Phản hồi JSON không hợp lệ: {ex.Message}");
    return 1;
}

// Gửi mọi truy vấn GraphQL tới cùng endpoint POST /graphql.
async Task<(HttpStatusCode Status, string Body)> SendGraphqlQueryAsync(string query)
{
    using var response = await httpClient.PostAsJsonAsync("graphql", new { query });
    var body = await response.Content.ReadAsStringAsync();
    return (response.StatusCode, body);
}

// Kiểm tra mỗi tài liệu chỉ chứa đúng các trường đã yêu cầu.
void EnsureFields(JsonElement document, string[] expectedFields, string context)
{
    var actualFields = document.EnumerateObject().Select(property => property.Name).ToList();

    if (actualFields.Count != expectedFields.Length ||
        !expectedFields.All(field => actualFields.Contains(field)))
    {
        throw new DemoException(
            $"{context}: các trường nhận được ({string.Join(", ", actualFields)}) " +
            $"không khớp mong đợi ({string.Join(", ", expectedFields)}).");
    }
}

sealed class DemoException(string message) : Exception(message);
