using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cent.Module;
using Cent.Module.Exams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cent.Tests;

public sealed class SimulatorBonusTests
{
    [Fact]
    public async Task Course_and_study_package_quotes_include_the_published_bonus_without_changing_their_price()
    {
        using var factory = new CentFactory(); using var client = factory.CreateClient();
        var auth = await Json(await TestAccounts.Create(factory, "simulator-course@example.com"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", auth.GetProperty("token").GetString());
        var (bonusId, _, _) = await Seed(factory);
        var studyPackageId = Guid.NewGuid().ToString();
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            var training = new CentTraining { Title = "Study course", Published = true };
            var document = new CentDocument { TrainingId = training.Id, Title = "Lesson", Published = true, PageCount = 1 };
            var product = new CentProduct { Title = "Course", Kind = "SUBJECT", TrainingId = training.Id, PriceRial = 250000, Active = true };
            db.AddRange(training, document, product,
                new CentCourse { Code = "bonus-course", Title = "Course", TrainingId = training.Id },
                new CentSubjectOffer { SubjectId = "bonus-course", ProductId = product.Id, Available = true, PlansJson = """[{"months":6,"priceRial":250000}]""" },
                new CentDocumentPage { DocumentId = document.Id, Number = 1, Width = 100, Height = 100, Image = "RIFF0000WEBPtest"u8.ToArray() },
                new CentRecommendedBundle { Id = studyPackageId, Title = "Study package", Active = true, SubjectsJson = """["bonus-course"]""", PlansJson = """[{"months":6,"priceRial":200000}]""" });
            await db.SaveChangesAsync();
        }
        foreach (var selection in new[] { new CartSelection("bonus-course", 6, false), new CartSelection(studyPackageId, 6, true) }) {
            var quote = await Json(await client.PostAsJsonAsync("/api/cent/v1/cart-quotes", new { items = new[] { selection } }));
            Assert.Equal(bonusId, quote.GetProperty("simulatorBonus").GetProperty("examVersionId").GetString());
            Assert.Equal(selection.IsPackage ? 200000 : 250000, quote.GetProperty("payableRial").GetInt64());
        }
    }

    [Fact]
    public async Task Bonus_is_granted_once_even_when_two_quotes_precede_payment_and_credit_expires()
    {
        using var factory = new CentFactory();
        using var client = factory.CreateClient();
        var auth = await Json(await TestAccounts.Create(factory, "simulator-bonus@example.com"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", auth.GetProperty("token").GetString());
        var (bonusId, packageId, _) = await Seed(factory);
        var first = await Quote(client, packageId);
        var second = await Quote(client, packageId);
        Assert.Equal(bonusId, first.GetProperty("simulatorBonus").GetProperty("examVersionId").GetString());
        Assert.Equal(0, first.GetProperty("payableRial").GetInt64());
        await Buy(client, first);
        await Buy(client, second);
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            Assert.Single(await db.Set<CentPackageExamAttempt>().Where(a => a.ExamVersionId == bonusId).ToArrayAsync());
            Assert.Equal(2, await db.Set<CentPackageExamAttempt>().CountAsync(a => a.ExamVersionId != bonusId));
            await db.Set<CentPackageExamAttempt>().Where(a => a.ExamVersionId == bonusId).ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAtUtc, DateTime.UtcNow.AddDays(-1)));
        }
        var next = await Quote(client, packageId);
        Assert.Equal(JsonValueKind.Null, next.GetProperty("simulatorBonus").ValueKind);
        var state = await Json(await client.GetAsync("/api/cent/v1/catalog/simulator-bonus"));
        Assert.True(state.GetProperty("owned").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/cent/v1/assessment/exam-versions/{bonusId}/checkout", new { })).StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_previously_purchased_standalone_bonus_is_not_added_to_a_package(bool storePackagePurchase)
    {
        using var factory = new CentFactory(); using var client = factory.CreateClient();
        var auth = await Json(await TestAccounts.Create(factory, "simulator-existing@example.com"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", auth.GetProperty("token").GetString());
        var (bonusId, packageId, freePackageId) = await Seed(factory);
        if (storePackagePurchase) {
            var firstFree = await Quote(client, freePackageId);
            var staleFree = await Quote(client, freePackageId);
            Assert.NotEqual(firstFree.GetProperty("id").GetGuid(), staleFree.GetProperty("id").GetGuid());
            Assert.Equal(freePackageId, staleFree.GetProperty("items")[0].GetProperty("selection").GetProperty("id").GetString());
            await Buy(client, firstFree);
            var received = await Json(await client.GetAsync("/api/cent/v1/catalog/simulator-bonus"));
            Assert.True(received.GetProperty("owned").GetBoolean());
            Assert.Equal(freePackageId, received.GetProperty("exam").GetProperty("packageId").GetString());
            using (var verifyScope = factory.Services.CreateScope()) {
                var db = verifyScope.ServiceProvider.GetRequiredService<CentDbContext>();
                var saved = await db.Set<CentSubjectQuote>().SingleAsync(q => q.Id == staleFree.GetProperty("id").GetGuid());
                Assert.Null(saved.OrderId);
                var parsed = JsonSerializer.Deserialize<SubjectQuote>(saved.PayloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.True(parsed.Items![0].Selection.IsPackage);
                Assert.Equal(freePackageId, parsed.Items[0].Selection.Id);
            }
            Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = staleFree.GetProperty("id").GetGuid(), requestId = Guid.NewGuid() })).StatusCode);
        } else {
            using var seedScope = factory.Services.CreateScope();
            var db = seedScope.ServiceProvider.GetRequiredService<CentDbContext>();
            db.Orders.Add(new CentOrder { UserId = auth.GetProperty("user").GetProperty("id").GetGuid(), ProductId = Guid.ParseExact(bonusId[7..], "N"), Kind = "EXAM_ATTEMPT", Title = "Previously purchased", Status = "PAID", AmountRial = 0, RequestId = Guid.NewGuid(), Provider = "NO_PAYMENT" });
            await db.SaveChangesAsync();
        }
        var quote = await Quote(client, packageId);
        Assert.Equal(JsonValueKind.Null, quote.GetProperty("simulatorBonus").ValueKind);
        await Buy(client, quote);
        using var scope = factory.Services.CreateScope();
        Assert.Equal(storePackagePurchase ? 1 : 0, await scope.ServiceProvider.GetRequiredService<CentDbContext>().Set<CentPackageExamAttempt>().CountAsync(a => a.ExamVersionId == bonusId));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/cent/v1/cart-quotes", new { items = new[] { new { id = freePackageId, months = 0, isPackage = true } } })).StatusCode);
    }

    private static async Task<(string BonusId, string PackageId, string FreePackageId)> Seed(CentFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
        var bonusProduct = new CentProduct { Title = "آزمون شبیه‌ساز شماره یک", Kind = "EXAM_ATTEMPT", Active = true, PriceRial = 100000 };
        var bonusId = "custom-" + bonusProduct.Id.ToString("N");
        var examId = "custom-" + Guid.NewGuid().ToString("N");
        var packageId = Guid.NewGuid().ToString();
        var freePackageId = Guid.NewGuid().ToString();
        db.AddRange(bonusProduct,
            new CentRecommendedBundle { Id = freePackageId, Title = bonusProduct.Title, Active = true, SubjectsJson = "[]", ExamVersionIdsJson = JsonSerializer.Serialize(new[] { bonusId }), PlansJson = """[{"months":0,"priceRial":100000,"salePriceRial":0}]""" },
            new CentExamVersion { Id = bonusId, ConfigurationRevision = Guid.NewGuid().ToString(), Title = bonusProduct.Title, ExamKind = "simulator", DefinitionJson = "{}", Status = "PUBLISHED", AvailableForNewStarts = true, StorePriceRial = 100000, StoreDiscountPriceRial = 0 },
            new CentExamVersion { Id = examId, ConfigurationRevision = Guid.NewGuid().ToString(), Title = "Published package exam", ExamKind = "simulator", DefinitionJson = "{}", Status = "PUBLISHED", AvailableForNewStarts = true, PackageOnly = true },
            new CentRecommendedBundle { Id = packageId, Title = "Published simulation package", Active = true, SubjectsJson = "[]", ExamVersionIdsJson = JsonSerializer.Serialize(new[] { examId }), PlansJson = """[{"months":0,"priceRial":0}]""" });
        await db.SaveChangesAsync();
        return (bonusId, packageId, freePackageId);
    }

    private static Task<JsonElement> Quote(HttpClient client, string packageId) => JsonResponse(client.PostAsJsonAsync("/api/cent/v1/cart-quotes", new { items = new[] { new { id = packageId, months = 0, isPackage = true } } }));
    private static Task<JsonElement> Buy(HttpClient client, JsonElement quote) => JsonResponse(client.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = quote.GetProperty("id").GetGuid(), requestId = Guid.NewGuid() }));
    private static async Task<JsonElement> JsonResponse(Task<HttpResponseMessage> response) => await Json(await response);
    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
