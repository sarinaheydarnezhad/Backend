using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

internal sealed class CentTrainingSample
{
    public Guid TrainingId { get; set; }
    public string FileName { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
}

internal static class CentTrainingSamples
{
    private const int MaxFileBytes = 40 * 1024 * 1024;
    private const int MaxRequestBytes = MaxFileBytes + 65536;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Map(RouteGroupBuilder group, RouteGroupBuilder admin)
    {
        admin.MapPut("/trainings/{id:guid}/with-sample", Save);
        group.MapGet("/courses/{code}/sample", Download);
    }

    private static async Task<IResult> Save(Guid id, HttpContext http, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        var request = http.Request;
        CentModule.Check(request.HasFormContentType, "اطلاعات نمونه رایگان معتبر نیست.");
        CentModule.Check(request.ContentLength is null or <= MaxRequestBytes, "حداکثر حجم فایل نمونه ۴۰ مگابایت است.", 413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxRequestBytes;
        http.Features.Set<IFormFeature>(new FormFeature(request, new FormOptions {
            MemoryBufferThreshold = MaxRequestBytes,
            MultipartBodyLengthLimit = MaxFileBytes,
            ValueLengthLimit = 65536
        }));

        IFormCollection form;
        CentAdminEndpoints.TrainingInput? input;
        try {
            form = await request.ReadFormAsync(ct);
            input = JsonSerializer.Deserialize<CentAdminEndpoints.TrainingInput>(form["training"].ToString(), Json);
        } catch (Exception e) when (e is InvalidDataException or JsonException) {
            throw new CentException(400, "invalid_sample", "اطلاعات نمونه رایگان معتبر نیست.");
        }
        var remove = form["removeSample"] == "true";
        var file = form.Files.GetFile("sample");
        CentModule.Check(input is not null && (remove ? form.Files.Count == 0 : file is not null && form.Files.Count == 1),
            "اطلاعات نمونه رایگان معتبر نیست.");
        if (remove) return await CentAdminEndpoints.SaveTraining(id, input!, actor, db, ct, removeSample: true);

        var name = file!.FileName.Replace('\\', '/').Split('/')[^1];
        var extension = Path.GetExtension(name).ToLowerInvariant();
        CentModule.Check(file.Length is > 0 and <= MaxFileBytes && name is { Length: > 0 and <= 240 }
            && !name.Any(char.IsControl) && extension is ".pdf" or ".html" or ".htm", "یک فایل PDF یا HTML معتبر برای نمونه رایگان انتخاب کنید.");
        var bytes = new byte[(int)file.Length];
        await using (var stream = file.OpenReadStream()) await stream.ReadExactlyAsync(bytes, ct);
        var prefix = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 1024));
        CentModule.Check(extension == ".pdf" ? prefix.Contains("%PDF-", StringComparison.Ordinal) : prefix.Contains('<') && !prefix.Contains('\0'),
            "محتوای فایل نمونه با فرمت آن سازگار نیست.");
        return await CentAdminEndpoints.SaveTraining(id, input!, actor, db, ct,
            sample: new CentTrainingSample { TrainingId = id, FileName = name, Bytes = bytes });
    }

    private static async Task<IResult> Download(string code, CentDbContext db, HttpContext http, CancellationToken ct)
    {
        var sample = await (from course in db.Courses.AsNoTracking()
                            join training in db.Trainings on course.TrainingId equals (Guid?)training.Id
                            join file in db.TrainingSamples on training.Id equals file.TrainingId
                            where course.Code == code && course.Active && training.Published
                            select new { file.FileName, file.Bytes }).SingleOrDefaultAsync(ct);
        if (sample is null) return Results.NotFound();
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(sample.Bytes, "application/octet-stream", sample.FileName);
    }
}
