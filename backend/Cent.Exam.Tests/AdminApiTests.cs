using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Cent.Module;
using Cent.Module.Curriculum;
using Cent.Module.Exams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cent.Exam.Tests;

public sealed partial class AdminApiTests
{
    private const string SamplePng = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4//8/AAX+Av4N70a4AAAAAElFTkSuQmCC";
    private const string SampleImage = "data:image/png;base64," + SamplePng;
    private const string ReplacementImage = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNgYGAAAAAEAAH2FzhVAAAAAElFTkSuQmCC";

    [Fact]
    public async Task Practice_timer_keeps_remaining_time_after_leaving_and_resuming()
    {
        await using var f = await Host.Create(examsEnabled: true);
        var attempt = new CentAttempt { UserId = f.Accounts["STUDENT"].Id, RequestId = Guid.NewGuid(), Kind = "practice" };
        await f.WithDb(async db => { db.Attempts.Add(attempt); await db.SaveChangesAsync(); });
        var id = Guid.NewGuid();
        var path = $"/api/cent/v1/attempts/{attempt.Id}/presence";
        f.As("ExamManager");
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PostAsJsonAsync(path, new { presenceId = id, action = "resume" })).StatusCode);
        f.As("STUDENT");
        async Task<JsonElement> Presence(Guid lease, string action) =>
            await Json(await f.Client.PostAsJsonAsync(path, new { presenceId = lease, action }));
        Assert.True((await Presence(id, "resume")).GetProperty("running").GetBoolean());
        var paused = await Presence(id, "pause");
        Assert.False(paused.GetProperty("running").GetBoolean());
        var remaining = paused.GetProperty("remainingMilliseconds").GetDouble();
        // Move both persisted times back equally to model a pause that lasts a day.
        await f.WithDb(async db => {
            var stored = (await db.Attempts.FindAsync(attempt.Id))!;
            stored.TimingLeaseUntil = stored.TimingLeaseUntil!.Value.AddDays(-1);
            stored.TimedDeadline = stored.TimedDeadline!.Value.AddDays(-1);
            await db.SaveChangesAsync();
        });
        var next = Guid.NewGuid();
        var resumed = await Presence(next, "resume");
        Assert.True(resumed.GetProperty("running").GetBoolean());
        Assert.Equal(remaining, resumed.GetProperty("remainingMilliseconds").GetDouble(), precision: 3);
        Assert.True((await Presence(id, "pause")).GetProperty("running").GetBoolean());
        Assert.True((await Presence(next, "heartbeat")).GetProperty("running").GetBoolean());
    }

    [Fact]
    public async Task Student_question_delivery_is_owner_scoped_uncacheable_and_throttled()
    {
        await using var f = await Host.Create(examsEnabled: true);
        f.Configuration["Cent:Reader:Protection:QuestionAccountPerMinute"] = "2";
        var attempt = new CentAttempt { UserId = f.Accounts["STUDENT"].Id, RequestId = Guid.NewGuid(), Kind = "practice" };
        var question = new CentQuestion { Subject = "math", Text = "Private practice question", OptionsJson = """["A","B","C"]""" };
        await f.WithDb(async db => {
            db.AddRange(question, attempt, new CentAttemptQuestion {
                AttemptId = attempt.Id, QuestionId = question.Id,
                SnapshotJson = JsonSerializer.Serialize(new QuestionSnapshot(question.Id, "math", "Arithmetic", "easy",
                    question.Text, ["A", "B", "C"], 1, "Private key"), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            });
            await db.SaveChangesAsync();
        });
        var path = $"/api/cent/v1/attempts/{attempt.Id}/resume";
        f.As("ExamManager");
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(path)).StatusCode);
        f.As("STUDENT");
        for (var i = 0; i < 2; i++) {
            var response = await f.Client.GetAsync(path);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var content = await Json(response);
            Assert.Equal(question.Text, content.GetProperty("questions")[0].GetProperty("text").GetString());
            Assert.False(content.GetProperty("questions")[0].TryGetProperty("correctAnswer", out _));
        }
        var denied = await f.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.NotNull(denied.Headers.RetryAfter);
        Assert.DoesNotContain(question.Text, await denied.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Simulator_access_can_be_edited_before_and_after_publication()
    {
        await using var f = await Host.Create(examsEnabled: true);
        const string admin = "/api/cent/v1/admin";
        const string drafts = admin + "/assessment-drafts";
        var question = new CentQuestion { Subject = "math", Kind = "simulator", Text = "Sample", OptionsJson = """["A","B","C"]""" };
        await f.WithDb(async db => {
            db.AddRange(new CentCourse { Code = "math", Title = "Math" }, question);
            await db.SaveChangesAsync();
        });
        f.As("ExamManager");
        (await f.Client.PutAsJsonAsync(admin + "/assessment-templates/simulator", new {
            kind = "simulator", revision = 0, sections = new[] { new { subjectId = "math", questionCount = 1, durationMinutes = 10 } }
        })).EnsureSuccessStatusCode();
        var requestId = Guid.NewGuid();
        var input = new {
            requestId, revision = 1, label = "Simulator", kind = "simulator", templateRevision = 1,
            sections = new[] { new { subjectId = "math", questionIds = new[] { question.Id } } }
        };
        var id = (await Json(await f.Client.PostAsJsonAsync(drafts, input))).GetProperty("id").GetString();
        var path = $"{drafts}/{id}";
        var subscription = new { revision = 1, priceRial = 0, discountPriceRial = (int?)null, subscriptionOnly = true };
        var priced = await Json(await f.Client.PutAsJsonAsync(path + "/pricing", subscription));
        Assert.Equal(2, priced.GetProperty("revision").GetInt32());
        (await f.Client.PutAsJsonAsync(path, input with { revision = 2, label = "Renamed simulator" })).EnsureSuccessStatusCode();
        var detail = await Json(await f.Client.GetAsync($"{admin}/assessments/{id}"));
        Assert.True(detail.GetProperty("draft").GetProperty("subscriptionOnly").GetBoolean());
        (await f.Client.PostAsJsonAsync(path + "/publish", subscription with { revision = 3 })).EnsureSuccessStatusCode();

        var paid = subscription with { revision = 4, priceRial = 200_000, discountPriceRial = 150_000, subscriptionOnly = false };
        var updated = await Json(await f.Client.PutAsJsonAsync(path + "/pricing", paid));
        Assert.Equal(5, updated.GetProperty("revision").GetInt32());
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync(path + "/pricing", paid)).StatusCode);
        detail = await Json(await f.Client.GetAsync($"{admin}/assessments/{id}"));
        Assert.Equal("PUBLISHED", detail.GetProperty("version").GetProperty("status").GetString());
        var draft = detail.GetProperty("draft");
        Assert.False(draft.GetProperty("subscriptionOnly").GetBoolean());
        Assert.Equal(150_000, draft.GetProperty("discountPriceRial").GetInt32());
        Assert.Equal(question.Id, draft.GetProperty("questions")[0].GetProperty("id").GetGuid());
        await f.WithDb(async db => {
            var product = await db.Products.SingleAsync(p => p.Id == requestId);
            Assert.True(product.Active);
            Assert.Equal(150_000, product.PriceRial);
        });
        (await f.Client.PutAsJsonAsync(path + "/pricing", subscription with { revision = 5, subscriptionOnly = false })).EnsureSuccessStatusCode();
        await f.WithDb(async db => Assert.False((await db.Products.SingleAsync(p => p.Id == requestId)).Active));
    }

    [Fact]
    public async Task Admin_must_archive_the_active_diagnostic_before_adding_or_publishing_another()
    {
        await using var f = await Host.Create(examsEnabled: true);
        const string admin = "/api/cent/v1/admin";
        const string drafts = admin + "/assessment-drafts";
        var question = new CentQuestion { Subject = "math", Kind = "diagnostic", Text = "Sample", OptionsJson = """["A","B","C"]""", ImageFile = SampleImage };
        await f.WithDb(async db => {
            db.AddRange(new CentCourse { Code = "math", Title = "Math" }, question);
            await db.SaveChangesAsync();
        });
        f.As("ExamManager");
        (await f.Client.PutAsJsonAsync(admin + "/assessment-templates/diagnostic", new {
            kind = "diagnostic", revision = 0, sections = new[] { new { subjectId = "math", questionCount = 1, durationMinutes = 10 } }
        })).EnsureSuccessStatusCode();
        var input = new {
            requestId = Guid.NewGuid(), label = "Placement one", kind = "diagnostic", templateRevision = 1,
            sections = new[] { new { subjectId = "math", questionIds = new[] { question.Id } } }
        };
        var first = await Json(await f.Client.PostAsJsonAsync(drafts, input));
        var second = await Json(await f.Client.PostAsJsonAsync(drafts, input with { requestId = Guid.NewGuid(), label = "Placement two" }));
        var firstId = first.GetProperty("id").GetString();
        var secondId = second.GetProperty("id").GetString();
        var price = new { revision = 1, priceRial = 0, subscriptionOnly = false };
        (await f.Client.PostAsJsonAsync($"{drafts}/{firstId}/publish", price)).EnsureSuccessStatusCode();

        var active = await Json(await f.Client.GetAsync(drafts + "/active-diagnostic"));
        Assert.Equal(firstId, active.GetProperty("active").GetProperty("id").GetString());
        f.As("STUDENT");
        var studentExam = (await Json(await f.Client.GetAsync("/api/cent/v1/placement-exam"))).GetProperty("exam");
        Assert.Equal(firstId, studentExam.GetProperty("id").GetString());
        Assert.Equal("Placement one", studentExam.GetProperty("title").GetString());
        var studentCourse = Assert.Single(studentExam.GetProperty("courses").EnumerateArray());
        Assert.Equal("math", studentCourse.GetProperty("code").GetString());
        Assert.Equal(1, studentCourse.GetProperty("questionCount").GetInt32());
        var started = await Json(await f.Client.PostAsJsonAsync("/api/cent/v1/attempts/", new {
            requestId = Guid.NewGuid(), kind = "diagnostic", versionId = firstId, courses = new[] { "math" }
        }));
        var assigned = Assert.Single(started.GetProperty("questions").EnumerateArray());
        Assert.Equal(question.Id, assigned.GetProperty("id").GetGuid());
        Assert.Equal(SampleImage, assigned.GetProperty("imageFile").GetString());
        Assert.False(assigned.TryGetProperty("correctAnswer", out _));
        f.As("ExamManager");
        var planned = input with { requestId = Guid.NewGuid(), label = "Placement three" };
        var blockedCreation = await f.Client.PostAsJsonAsync(drafts, planned);
        Assert.Equal(HttpStatusCode.Conflict, blockedCreation.StatusCode);
        Assert.Equal("active_diagnostic_exists", (await blockedCreation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        using var workbook = new MultipartFormDataContent();
        workbook.Add(new StringContent(CentExamJson.Write(planned)), "draft");
        workbook.Add(new ByteArrayContent([1]), "math", "questions.xlsx");
        var blockedImport = await f.Client.PostAsync(drafts + "/excel", workbook);
        Assert.Equal(HttpStatusCode.Conflict, blockedImport.StatusCode);
        Assert.Equal("active_diagnostic_exists", (await blockedImport.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        var blockedPublication = await f.Client.PostAsJsonAsync($"{drafts}/{secondId}/publish", price);
        Assert.Equal(HttpStatusCode.Conflict, blockedPublication.StatusCode);
        Assert.Equal("active_diagnostic_exists", (await blockedPublication.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        await f.WithDb(async db => {
            await Assert.ThrowsAsync<SqliteException>(() => db.ExamVersions.Where(v => v.Id == secondId)
                .ExecuteUpdateAsync(set => set.SetProperty(v => v.Status, "PUBLISHED").SetProperty(v => v.AvailableForNewStarts, true)));
        });

        (await f.Client.PostAsJsonAsync($"{drafts}/{firstId}/archive", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync($"{drafts}/{firstId}/unarchive", new { })).StatusCode);
        (await f.Client.PostAsJsonAsync(drafts, planned)).EnsureSuccessStatusCode();
        (await f.Client.PostAsJsonAsync($"{drafts}/{secondId}/publish", price)).EnsureSuccessStatusCode();
        active = await Json(await f.Client.GetAsync(drafts + "/active-diagnostic"));
        Assert.Equal(secondId, active.GetProperty("active").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Practice_excel_requires_an_exact_topic_and_preserves_published_kind_on_reimport()
    {
        await using var f = await Host.Create(examsEnabled: true);
        var topic = Guid.NewGuid();
        var chapter = Guid.NewGuid();
        var source = Guid.NewGuid();
        await f.WithDb(async db => {
            db.Courses.Add(new CentCourse { Code = "practice-import", Title = "Practice fixture" });
            db.Sources.Add(new CentSource { Id = source, CourseCode = "practice-import", FileName = "fixture.html" });
            db.Chapters.Add(new CentChapter { Id = chapter, SourceId = source, CourseCode = "practice-import" });
            db.Topics.Add(new CentTopic { Id = topic, ChapterId = chapter, CourseCode = "practice-import", Title = "Exact fixture topic" });
            await db.SaveChangesAsync();
        });
        f.As("ExamManager");
        string[] columns = ["subject", "topic_id", "difficulty", "kind", "question", "option_1", "option_2", "option_3", "correct_option", "active"];
        string[] row = ["practice-import", topic.ToString(), "easy", "practice", "Reviewed practice item", "One", "Two", "Three", "2", "TRUE"];
        async Task<JsonElement> Upload(string[] cells) {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(QuestionWorkbook(columns, cells)), "file", "practice.xlsx");
            return await Json(await f.Client.PostAsync("/api/cent/v1/admin/questions/import", form));
        }
        var invalid = row.ToArray(); invalid[1] = "";
        Assert.Equal(0, (await Upload(invalid)).GetProperty("inserted").GetInt32());
        invalid[1] = Guid.NewGuid().ToString();
        Assert.Equal(0, (await Upload(invalid)).GetProperty("inserted").GetInt32());
        var result = await Upload(row);
        Assert.Equal(1, result.GetProperty("inserted").GetInt32());
        var question = Assert.Single(result.GetProperty("questions").EnumerateArray());
        Assert.Equal("practice", question.GetProperty("kind").GetString());
        Assert.True(question.GetProperty("active").GetBoolean());
        Assert.Equal(topic, question.GetProperty("topicId").GetGuid());
        Assert.Equal("Exact fixture topic", question.GetProperty("topic").GetString());
        Assert.Equal(1, (await Upload(row)).GetProperty("alreadyImported").GetInt32());
    }

    [Fact]
    public async Task Question_images_import_edit_and_remove()
    {
        await using var f = await Host.Create(examsEnabled: true);
        const string prefix = "/api/cent/v1/admin/questions";
        const string subject = "question-images";
        await f.WithDb(async db => {
            db.Courses.Add(new CentCourse { Code = subject, Title = "Question image course" });
            await db.SaveChangesAsync();
        });
        string[] columns = ["subject", "difficulty", "kind", "question", "option_1", "option_2", "option_3", "correct_option", "active", "image"];
        string[] row = [subject, "easy", "simulator", "Sample", "One", "Two", "Three", "1", "TRUE", ""];
        async Task<JsonElement> Upload(byte[] data) {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(data), "file", "questions.xlsx");
            return await Json(await f.Client.PostAsync(prefix + "/import", form));
        }
        f.As("ExamManager");
        var misplaced = await Upload(AttachWorkbookImage(QuestionWorkbook(columns, row), column: 8));
        Assert.Equal(0, misplaced.GetProperty("inserted").GetInt32());
        Assert.Equal(2, misplaced.GetProperty("errors")[0].GetProperty("row").GetInt32());

        var workbook = AttachWorkbookImage(QuestionWorkbook(columns, row, [..row.Take(3), "Plain question", ..row.Skip(4)]), column: 9);
        var uploaded = await Upload(workbook);
        Assert.Equal(2, uploaded.GetProperty("inserted").GetInt32());
        var questions = uploaded.GetProperty("questions");
        Assert.Equal(SampleImage, questions[0].GetProperty("imageFile").GetString());
        Assert.Equal(JsonValueKind.Null, questions[1].GetProperty("imageFile").ValueKind);
        var id = questions[0].GetProperty("id").GetGuid();
        Assert.Equal(2, (await Upload(workbook)).GetProperty("alreadyImported").GetInt32());

        var question = new QuestionInput(subject, "", "easy", "Sample", ["One", "Two", "Three"], 0, "", "simulator", true);
        var path = $"{prefix}/{id}";
        var invalid = question with { Image = new("data:image/png;base64,AAAA") };
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(path, invalid)).StatusCode);
        Assert.Equal(SampleImage, (await Json(await f.Client.PutAsJsonAsync(path, question))).GetProperty("imageFile").GetString());

        f.As("STUDENT");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PutAsJsonAsync(path + "/image", new QuestionImageInput(null))).StatusCode);
        f.As("ExamManager");
        Assert.Equal(ReplacementImage, (await Json(await f.Client.PutAsJsonAsync(path, question with { Image = new(ReplacementImage) })))
            .GetProperty("imageFile").GetString());
        Assert.Equal(JsonValueKind.Null, (await Json(await f.Client.PutAsJsonAsync(path + "/image", new QuestionImageInput(null))))
            .GetProperty("imageFile").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await Upload(workbook)).GetProperty("questions")[0].GetProperty("imageFile").ValueKind);
    }

    private static byte[] AttachWorkbookImage(byte[] workbook, int column)
    {
        using var buffer = new MemoryStream();
        buffer.Write(workbook);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true)) {
            const string sheetName = "xl/worksheets/sheet1.xml";
            var entry = zip.GetEntry(sheetName)!;
            XDocument sheet;
            using (var content = entry.Open()) sheet = XDocument.Load(content);
            entry.Delete();
            XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            sheet.Root!.Add(new XElement(sheet.Root.Name.Namespace + "drawing", new XAttribute(rel + "id", "rId1")));
            void Add(string name, string content) {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            Add(sheetName, sheet.ToString(SaveOptions.DisableFormatting));
            Add("xl/worksheets/_rels/sheet1.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing" Target="../drawings/drawing1.xml"/>
                </Relationships>
                """);
            Add("xl/drawings/drawing1.xml", $$"""
                <xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing"
                          xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main"
                          xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <xdr:oneCellAnchor><xdr:from><xdr:col>{{column}}</xdr:col><xdr:row>1</xdr:row></xdr:from>
                    <xdr:pic><xdr:blipFill><a:blip r:embed="rId1"/></xdr:blipFill></xdr:pic>
                  </xdr:oneCellAnchor>
                </xdr:wsDr>
                """);
            Add("xl/drawings/_rels/drawing1.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/image" Target="/xl/media/image1.png"/>
                </Relationships>
                """);
            using var image = zip.CreateEntry("xl/media/image1.png").Open();
            image.Write(Convert.FromBase64String(SamplePng));
        }
        return buffer.ToArray();
    }

    [Fact]
    public async Task Excel_import_is_atomic_and_returns_editable_questions_without_duplicates()
    {
        await using var f = await Host.Create(examsEnabled: true);
        const string prefix = "/api/cent/v1/admin/questions";
        const string subject = "excel-import-math";
        await f.WithDb(async db => {
            db.Courses.Add(new CentCourse { Code = subject, Title = "Excel import fixture" });
            await db.SaveChangesAsync();
        });
        string[] columns = ["subject", "topic", "difficulty", "kind", "question", "option_1", "option_2", "option_3", "correct_option", "explanation"];
        string[] first = [subject, "", "easy", "diagnostic", "First imported question", "A", "B", "C", "۲", "The second choice."];
        string[] second = [subject, "Numbers", "medium", "simulator", "Second imported question", "D", "E", "F", "1", "The first choice."];
        var workbook = QuestionWorkbook(columns, first, second);
        async Task<HttpResponseMessage> Upload(byte[] data)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(data), "file", "questions.xlsx");
            return await f.Client.PostAsync(prefix + "/import", form);
        }

        f.As("STUDENT");
        Assert.Equal(HttpStatusCode.Forbidden, (await Upload(workbook)).StatusCode);
        f.As("ExamManager");
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload([1, 2, 3])).StatusCode);
        var invalid = second.ToArray();
        invalid[8] = "0";
        var rejectedResponse = await Upload(QuestionWorkbook(columns, first, invalid));
        Assert.True(rejectedResponse.IsSuccessStatusCode, await rejectedResponse.Content.ReadAsStringAsync());
        var rejected = await Json(rejectedResponse);
        Assert.Equal(0, rejected.GetProperty("inserted").GetInt32());
        Assert.Equal(3, rejected.GetProperty("errors")[0].GetProperty("row").GetInt32());
        await f.WithDb(async db => Assert.Equal(0, await db.Questions.CountAsync(q => q.Subject == subject)));

        var imported = await Json(await Upload(workbook));
        Assert.Equal(2, imported.GetProperty("inserted").GetInt32());
        Assert.Equal(0, imported.GetProperty("errors").GetArrayLength());
        var questions = imported.GetProperty("questions");
        var id = questions[0].GetProperty("id").GetGuid();
        Assert.Equal("", questions[0].GetProperty("topic").GetString());
        Assert.Equal(1, questions[0].GetProperty("correctAnswer").GetInt32());
        Assert.False(questions[0].GetProperty("active").GetBoolean());
        var repeated = await Json(await Upload(workbook));
        Assert.Equal(0, repeated.GetProperty("inserted").GetInt32());
        Assert.Equal(2, repeated.GetProperty("alreadyImported").GetInt32());
        Assert.Equal(id, repeated.GetProperty("questions")[0].GetProperty("id").GetGuid());

        var edit = new { subject, topic = "", difficulty = "easy", kind = "diagnostic", text = "Edited after import",
            options = new[] { "A", "B", "C" }, correctAnswer = 2, explanation = "Updated explanation", active = false };
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync($"{prefix}/{id}", edit with { correctAnswer = 3 })).StatusCode);
        (await f.Client.PutAsJsonAsync($"{prefix}/{id}", edit)).EnsureSuccessStatusCode();
        await f.WithDb(async db => Assert.Equal(edit.text, (await db.Questions.FindAsync(id))!.Text));
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.DeleteAsync($"{prefix}/{id}")).StatusCode);
        await f.WithDb(async db => Assert.Equal(1, await db.Questions.CountAsync(q => q.Subject == subject)));
    }

    [Fact]
    public async Task Exam_excel_validates_each_section_and_commits_bank_questions_with_the_new_draft()
    {
        await using var f = await Host.Create(examsEnabled: true);
        const string math = "excel-exam-math";
        const string logic = "excel-exam-logic";
        const string admin = "/api/cent/v1/admin";
        const string excel = admin + "/assessment-drafts/excel";
        var existing = new CentQuestion { Subject = math, Topic = "Numbers", Kind = "diagnostic",
            Text = "Existing bank question", OptionsJson = "[\"A\",\"B\",\"C\"]", CorrectAnswer = 1 };
        await f.WithDb(async db => {
            db.AddRange(new CentCourse { Code = math, Title = "Math Excel" }, new CentCourse { Code = logic, Title = "Logic Excel" }, existing);
            await db.SaveChangesAsync();
        });
        f.As("ExamManager");
        var template = await Json(await f.Client.PutAsJsonAsync(admin + "/assessment-templates/diagnostic", new {
            kind = "diagnostic", revision = 0, sections = new[] {
                new { subjectId = math, topic = (string?)null, questionCount = 2, durationMinutes = 10 },
                new { subjectId = logic, topic = (string?)"Deduction", questionCount = 1, durationMinutes = 10 }
            }
        }));
        var requestId = Guid.NewGuid();
        var draftId = $"custom-{requestId:N}";
        var input = new { requestId, label = "Exam built from Excel", kind = "diagnostic",
            templateRevision = template.GetProperty("revision").GetInt32(), sections = new[] {
                new { subjectId = math, questionIds = new[] { existing.Id } },
                new { subjectId = logic, questionIds = Array.Empty<Guid>() }
            } };
        string[] columns = ["subject", "topic", "difficulty", "kind", "question", "option_1", "option_2", "option_3", "correct_option", "image"];
        string[] mathRow = ["", "", "easy", "", "Math question from workbook", "A", "B", "C", "2", ""];
        string[] logicRow = ["", "", "medium", "", "Logic question from workbook", "X", "Y", "Z", "3", ""];
        var mathFile = AttachWorkbookImage(QuestionWorkbook(columns, mathRow), column: 9);
        async Task<HttpResponseMessage> Save(string path, byte[] logicFile)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(JsonSerializer.Serialize(input)), "draft");
            form.Add(new ByteArrayContent(mathFile), math, "math.xlsx");
            form.Add(new ByteArrayContent(logicFile), logic, "logic.xlsx");
            return await f.Client.PostAsync(path, form);
        }

        var wrongTopic = logicRow.ToArray();
        wrongTopic[1] = "Different topic";
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(excel, QuestionWorkbook(columns, logicRow, logicRow))).StatusCode);
        var topicError = await Save(excel, QuestionWorkbook(columns, wrongTopic));
        Assert.Equal(HttpStatusCode.BadRequest, topicError.StatusCode);
        Assert.Contains("Logic Excel", (await JsonDocument.ParseAsync(await topicError.Content.ReadAsStreamAsync())).RootElement.GetProperty("message").GetString());
        var file = QuestionWorkbook(columns, logicRow);
        var preview = await Json(await Save(excel + "/preview", file));
        Assert.Equal(3, preview.GetProperty("questions").GetArrayLength());
        Assert.Equal(SampleImage, preview.GetProperty("questions")[1].GetProperty("imageFile").GetString());
        await f.WithDb(async db => {
            Assert.Equal(1, await db.Questions.CountAsync(q => q.Subject == math || q.Subject == logic));
            Assert.False(await db.ExamVersions.AnyAsync(v => v.Id == draftId));
        });
        Assert.Equal(draftId, (await Json(await Save(excel, file))).GetProperty("id").GetString());
        Assert.Equal(draftId, (await Json(await Save(excel, file))).GetProperty("id").GetString());
        await f.WithDb(async db => {
            var version = await db.ExamVersions.SingleAsync(v => v.Id == draftId);
            using var definition = JsonDocument.Parse(version.DefinitionJson);
            Assert.False(definition.RootElement.TryGetProperty("questions", out _));
            Assert.False(definition.RootElement.TryGetProperty("questionIds", out _));
            Assert.False(definition.RootElement.TryGetProperty("label", out _));
            Assert.Equal(input.label, version.Title);
            Assert.Equal("diagnostic", version.ExamKind);
            var ids = await db.Set<CentExamVersionQuestion>().Where(q => q.ExamVersionId == draftId)
                .OrderBy(q => q.Position).Select(q => q.QuestionId!.Value).ToArrayAsync();
            Assert.Equal(existing.Id, ids[0]);
            Assert.Equal(preview.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetGuid()), ids);
            Assert.Equal(3, await db.Questions.CountAsync(q => q.Subject == math || q.Subject == logic));
            Assert.Equal(ids.Length, await db.Questions.CountAsync(q => ids.Contains(q.Id)));
            var importedMath = await db.Questions.SingleAsync(q => q.Id == ids[1]);
            Assert.Equal("", importedMath.Topic);
            Assert.Equal(SampleImage, importedMath.ImageFile);
            Assert.Equal("Deduction", (await db.Questions.SingleAsync(q => q.Id == ids[2])).Topic);
        });
    }

    private static byte[] QuestionWorkbook(params string[][] rows)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true)) {
            void Add(string name, string content)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
            Add("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);
            Add("_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Add("xl/workbook.xml", """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Questions" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Add("xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                </Relationships>
                """);
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var sheet = new XElement(ns + "worksheet",
                new XElement(ns + "dimension", new XAttribute("ref", $"A1:{(char)('A' + rows[0].Length - 1)}{rows.Length}")),
                new XElement(ns + "sheetData",
                rows.Select((row, i) => new XElement(ns + "row", new XAttribute("r", i + 1),
                    row.Select((value, j) => new XElement(ns + "c", new XAttribute("r", $"{(char)('A' + j)}{i + 1}"),
                        new XAttribute("t", "inlineStr"), new XElement(ns + "is", new XElement(ns + "t", value))))))));
            Add("xl/worksheets/sheet1.xml", sheet.ToString(SaveOptions.DisableFormatting));
        }
        return buffer.ToArray();
    }

    private sealed class Host : IAsyncDisposable
    {
        public SqliteConnection Connection = new("Data Source=:memory:");
        public WebApplication App = null!;
        public HttpClient Client = null!;
        public Dictionary<string, (Guid Id, string Token)> Accounts = [];
        public IConfiguration Configuration = null!;
        public static async Task<Host> Create(bool initialSuper = true, bool examsEnabled = false)
        {
            var f = new Host(); await f.Connection.OpenAsync();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" }); builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string,string?> {
                ["Cent:Enabled"] = "true", ["Cent:ClientBaseUrl"] = "http://localhost/cent-s", ["Cent:PublicApiBaseUrl"] = "http://localhost",
                ["Cent:Payments:AllowDevelopmentMock"] = "true", ["Cent:BootstrapToken"] = new string('s', 64),
                ["Cent:Exams:Enabled"] = examsEnabled ? "true" : "false"
            });
            f.Configuration = builder.Configuration;
            builder.Services.AddCentModule(builder.Configuration);
            builder.Services.RemoveAll<CentDbContext>(); builder.Services.RemoveAll<DbContextOptions<CentDbContext>>();
            builder.Services.AddScoped<CentDbContext>(_ => new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(f.Connection).Options));
            f.App = builder.Build(); f.App.UseRouting(); f.App.UseCentModule(); f.App.UseAuthentication(); f.App.UseRateLimiter(); f.App.UseAuthorization(); f.App.MapCentModule();
            using (var scope = f.App.Services.CreateScope()) {
                var db = scope.ServiceProvider.GetRequiredService<CentDbContext>(); await db.Database.EnsureCreatedAsync();
                foreach (var role in CentAdminSecurity.Roles.Concat(["STUDENT", "ADMIN"])) {
                    if (!initialSuper && role is "SuperAdmin" or "ADMIN") continue;
                    var u = new CentUser { Role = role, Name = role + " Fixture", Email = role + "@example.invalid", NormalizedEmail = role.ToUpperInvariant() + "@EXAMPLE.INVALID", GoogleSubject = role == "STUDENT" ? null : "test:" + role };
                    db.Users.Add(u); var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
                    db.Sessions.Add(new() { UserId = u.Id, TokenHash = CentModule.Hash(token), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) }); f.Accounts[role] = (u.Id, token);
                }
                await db.SaveChangesAsync();
            }
            await f.App.StartAsync(); f.Client = f.App.GetTestClient(); return f;
        }
        public void As(string? role) => Client.DefaultRequestHeaders.Authorization = role is null ? null : new AuthenticationHeaderValue("Bearer", Accounts[role].Token);
        public async Task WithDb(Func<CentDbContext, Task> action) { using var scope = App.Services.CreateScope(); await action(scope.ServiceProvider.GetRequiredService<CentDbContext>()); }
        public async ValueTask DisposeAsync() { Client.Dispose(); await App.DisposeAsync(); await Connection.DisposeAsync(); }
    }
    private static async Task<JsonElement> Json(HttpResponseMessage response) { response.EnsureSuccessStatusCode(); return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone(); }

    [Fact]
    public async Task Profile_name_update_validates_persists_and_only_affects_the_signed_in_user()
    {
        await using var f = await Host.Create();
        const string profile = "/api/cent/v1/me";
        const string name = "زهرا رضایی";
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.PatchAsJsonAsync(profile, new { name })).StatusCode);
        f.As("STUDENT");
        foreach (var invalid in new[] { "", "   ", new string('a', 121) }) {
            var response = await f.Client.PatchAsJsonAsync(profile, new { name = invalid });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var saved = await Json(await f.Client.PatchAsJsonAsync(profile, new {
            name = $"  {name}  ", id = f.Accounts["SuperAdmin"].Id, role = "SuperAdmin"
        }));
        Assert.Equal(f.Accounts["STUDENT"].Id, saved.GetProperty("id").GetGuid());
        Assert.Equal("STUDENT", saved.GetProperty("role").GetString());
        Assert.Equal(name, saved.GetProperty("name").GetString());
        var read = await Json(await f.Client.GetAsync(profile));
        Assert.Equal(name, read.GetProperty("name").GetString());
        f.As("SuperAdmin");
        Assert.Equal("SuperAdmin Fixture", (await Json(await f.Client.GetAsync(profile))).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Standalone_product_routes_are_removed_and_existing_access_is_preserved()
    {
        await using var f = await Host.Create();
        const string root = "/api/cent/v1";
        var parent = new { code = "custom-math", title = "Math", englishTitle = "Math", sortOrder = 0, active = true };
        var trainingId = Guid.NewGuid();
        f.As("SuperAdmin");
        (await f.Client.PostAsJsonAsync($"{root}/admin/curriculum/courses", parent)).EnsureSuccessStatusCode();
        var parents = await Json(await f.Client.GetAsync($"{root}/admin/training-parents"));
        Assert.Equal(parent.code, Assert.Single(parents.EnumerateArray()).GetProperty("code").GetString());
        var training = new { title = "aaa", description = "", includedInSubscription = false, published = true, courseCode = parent.code };
        (await f.Client.PutAsJsonAsync($"{root}/admin/trainings/{trainingId}", training)).EnsureSuccessStatusCode();
        parents = await Json(await f.Client.GetAsync($"{root}/admin/training-parents"));
        var occupied = Assert.Single(parents.EnumerateArray());
        Assert.Equal(trainingId, occupied.GetProperty("trainingId").GetGuid());
        Assert.Equal(training.title, occupied.GetProperty("trainingTitle").GetString());
        Assert.Equal(HttpStatusCode.Conflict,
            (await f.Client.PutAsJsonAsync($"{root}/admin/trainings/{Guid.NewGuid()}", training with { title = "Different training" })).StatusCode);
        var library = await Json(await f.Client.GetAsync($"{root}/admin/training-library?search=aaa"));
        Assert.Equal(parent.code, Assert.Single(library.GetProperty("items").EnumerateArray()).GetProperty("courseCode").GetString());
        var product = new CentProduct { Title = "Legacy training", Kind = "TRAINING", TrainingId = trainingId, PriceRial = 100_000 };
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync($"{root}/admin/products")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync($"{root}/admin/product-options")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PutAsJsonAsync($"{root}/admin/products/{product.Id}", product)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.DeleteAsync($"{root}/admin/products/{product.Id}")).StatusCode);
        var document = new CentDocument { TrainingId = trainingId, Title = "Uploaded lesson", Published = true, PageCount = 1 };
        var owner = f.Accounts["STUDENT"].Id;
        var order = new CentOrder { UserId = owner, ProductId = product.Id, RequestId = Guid.NewGuid(), TrainingId = trainingId,
            Title = product.Title, Kind = product.Kind, AmountRial = product.PriceRial, Status = "PAID" };
        await f.WithDb(async db => {
            db.AddRange(document, product, order, new CentEntitlement { UserId = owner, OrderId = order.Id,
                Kind = order.Kind, TrainingId = trainingId, StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            await db.SaveChangesAsync();
        });
        var curriculum = await Json(await f.Client.GetAsync($"{root}/curriculum"));
        Assert.Equal(parent.code, Assert.Single(curriculum.GetProperty("documents").EnumerateArray()).GetProperty("courseCode").GetString());

        f.As("STUDENT");
        var catalog = await Json(await f.Client.GetAsync($"{root}/catalog"));
        Assert.Empty(catalog.GetProperty("products").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PostAsJsonAsync($"{root}/checkout",
            new { productId = product.Id, requestId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(order.Id, Assert.Single((await Json(await f.Client.GetAsync($"{root}/me/orders"))).EnumerateArray()).GetProperty("id").GetGuid());

        f.As("SuperAdmin");
        (await f.Client.PutAsJsonAsync($"{root}/admin/curriculum/courses/{parent.code}", parent with { active = false })).EnsureSuccessStatusCode();
        catalog = await Json(await f.Client.GetAsync($"{root}/catalog"));
        Assert.Empty(catalog.GetProperty("products").EnumerateArray());
        f.As("STUDENT");
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync($"{root}/documents/{document.Id}")).StatusCode);
    }

    [Fact]
    public async Task Published_admin_resources_can_be_sold_with_timed_pricing_without_a_curriculum_import()
    {
        await using var f = await Host.Create();
        f.Configuration["Cent:Payments:AllowDevelopmentMock"] = "false";
        const string root = "/api/cent/v1";
        const string admin = root + "/admin";
        const string code = "custom-course";
        var trainingId = Guid.NewGuid();
        var offerPath = $"{admin}/subject-offers/{code}";
        f.As("ContentManager");
        (await f.Client.PostAsJsonAsync($"{admin}/curriculum/courses",
            new { code, title = "Custom course", englishTitle = "Custom course", sortOrder = 0, active = true })).EnsureSuccessStatusCode();
        (await f.Client.PutAsJsonAsync($"{admin}/trainings/{trainingId}",
            new { title = "Training", description = "", includedInSubscription = false, published = true, courseCode = code })).EnsureSuccessStatusCode();
        var documentId = (await Json(await f.Client.PostAsJsonAsync($"{admin}/documents",
            new { trainingId, title = "Uploaded lesson", pageCount = 1, sortOrder = 0 }))).GetProperty("id").GetGuid();

        f.As("FinanceManager");
        (await f.Client.PostAsJsonAsync($"{admin}/subject-offers/prepare", new { })).EnsureSuccessStatusCode();
        (await f.Client.PutAsJsonAsync($"{offerPath}/pricing",
            new { plans = new[] { new { months = 3, priceRial = 100_000 } } })).EnsureSuccessStatusCode();
        (await f.Client.PutAsJsonAsync(offerPath, new { available = true })).EnsureSuccessStatusCode();
        async Task<JsonElement> Subject() => Assert.Single((await Json(await f.Client.GetAsync($"{root}/catalog")))
            .GetProperty("subjects").EnumerateArray());
        Assert.False((await Subject()).GetProperty("available").GetBoolean());

        f.As("ContentManager");
        byte[] page = [82, 73, 70, 70, 12, 0, 0, 0, 87, 69, 66, 80, 0, 0, 0, 0, 0, 0, 0, 0];
        using var image = new ByteArrayContent(page);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
        (await f.Client.PutAsync($"{admin}/documents/{documentId}/pages/1?width=100&height=100", image)).EnsureSuccessStatusCode();
        (await f.Client.PostAsJsonAsync($"{admin}/documents/{documentId}/publish",
            new { sections = new[] { new { title = "Lesson", startPage = 1 } } })).EnsureSuccessStatusCode();

        f.As("STUDENT");
        var subject = await Subject();
        Assert.True(subject.GetProperty("available").GetBoolean());
        Assert.Equal(1, subject.GetProperty("published").GetProperty("lessons").GetInt32());
        Assert.Equal(0, subject.GetProperty("reviewed").GetProperty("lessons").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync($"{root}/documents/{documentId}")).StatusCode);
        var quote = await Json(await f.Client.PostAsJsonAsync($"{root}/cart-quotes",
            new { items = new[] { new { id = code, months = 3, isPackage = false } } }));
        Assert.Equal(100_000, quote.GetProperty("payableRial").GetInt64());
        var order = await Json(await f.Client.PostAsJsonAsync($"{root}/subject-checkout",
            new { quoteId = quote.GetProperty("id").GetGuid(), requestId = Guid.NewGuid(), acceptRenewal = false }));
        Assert.Equal("PAID", order.GetProperty("status").GetString());
        var library = await Json(await f.Client.GetAsync($"{root}/me/library"));
        Assert.Equal(documentId, Assert.Single(library.GetProperty("readableDocumentIds").EnumerateArray()).GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync($"{root}/documents/{documentId}")).StatusCode);

        f.As("FinanceManager");
        (await f.Client.PutAsJsonAsync(offerPath, new { available = false })).EnsureSuccessStatusCode();
        Assert.False((await Subject()).GetProperty("available").GetBoolean());
        f.As("STUDENT");
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync($"{root}/documents/{documentId}")).StatusCode);
    }

    [Fact]
    public async Task Storefront_lists_active_packages_while_course_sales_are_pending()
    {
        await using var f = await Host.Create();
        const string root = "/api/cent/v1";
        var subjects = new[] { "math", "physics" };
        await f.WithDb(async db => {
            foreach (var code in subjects) {
                var training = new CentTraining { Title = code, Published = true };
                db.AddRange(training, new CentCourse { Code = code, Title = code, TrainingId = training.Id });
            }
            await db.SaveChangesAsync();
            await CentSubjectCatalog.PrepareOffers(db);
        });
        f.As("FinanceManager");
        var active = Guid.NewGuid();
        var input = new { title = "Visible package", subjectIds = subjects, active = true,
            plans = new[] { new { months = 12, priceRial = 200_000 } } };
        (await f.Client.PutAsJsonAsync($"{root}/admin/store-packages/{active}", input)).EnsureSuccessStatusCode();
        (await f.Client.PutAsJsonAsync($"{root}/admin/store-packages/{Guid.NewGuid()}", input with { active = false })).EnsureSuccessStatusCode();

        f.As(null);
        var catalog = await Json(await f.Client.GetAsync($"{root}/catalog"));
        Assert.All(catalog.GetProperty("subjects").EnumerateArray(), course => Assert.False(course.GetProperty("available").GetBoolean()));
        var package = Assert.Single(catalog.GetProperty("packages").EnumerateArray());
        Assert.Equal(active, package.GetProperty("id").GetGuid());
        Assert.Equal(input.title, package.GetProperty("title").GetString());

        f.As("STUDENT");
        var result = await f.Client.PostAsJsonAsync($"{root}/cart-quotes",
            new { items = new[] { new { id = active.ToString(), months = 12, isPackage = true } } });
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
    }

    [Fact]
    public async Task Finance_can_change_simulator_price_and_select_it_for_a_package()
    {
        await using var f = await Host.Create(examsEnabled: true);
        const string root = "/api/cent/v1";
        const string admin = root + "/admin/simulator-products";
        var productId = Guid.NewGuid();
        var id = "custom-" + productId.ToString("N");
        var definition = new {
            label = "Priced Simulator", durationMinutes = 10, questionIds = Array.Empty<Guid>(),
            template = new { kind = "simulator", revision = 1, sections = new[] { new { subjectId = "math", questionCount = 1, durationMinutes = 10 } } }
        };
        await f.WithDb(async db => {
            var course = new CentTraining { Title = "Math course", Published = true };
            db.AddRange(course, new CentCourse { Code = "math", Title = "Math", TrainingId = course.Id },
                new CentExamVersion { Id = id, ConfigurationRevision = id, Status = "PUBLISHED", AvailableForNewStarts = true,
                    Revision = 1, DefinitionJson = CentExamJson.Write(definition) });
            await db.SaveChangesAsync();
            await CentSubjectCatalog.PrepareOffers(db);
        });
        var price = new { revision = 1, priceRial = 100_000, discountPriceRial = (int?)80_000, packageOnly = false };
        f.As("ExamManager");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PutAsJsonAsync($"{admin}/{id}/pricing", price)).StatusCode);
        f.As("FinanceManager");
        var offer = Assert.Single((await Json(await f.Client.GetAsync(admin))).EnumerateArray());
        Assert.Equal(id, offer.GetProperty("id").GetString());
        (await f.Client.PutAsJsonAsync($"{admin}/{id}/pricing", price)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync($"{admin}/{id}/pricing", price)).StatusCode);
        await f.WithDb(async db => {
            var product = await db.Products.SingleAsync(p => p.Id == productId);
            Assert.True(product.Active);
            Assert.Equal(80_000, product.PriceRial);
        });
        var packageId = Guid.NewGuid();
        (await f.Client.PutAsJsonAsync($"{root}/admin/store-packages/{packageId}", new {
            title = "Math and simulator", subjectIds = new[] { "math" }, examVersionIds = new[] { id }, active = true,
            plans = new[] { new { months = 1, priceRial = 150_000 } }
        })).EnsureSuccessStatusCode();
        (await f.Client.PutAsJsonAsync($"{admin}/{id}/pricing", price with {
            revision = 2, priceRial = 0, discountPriceRial = null, packageOnly = true
        })).EnsureSuccessStatusCode();
        await f.WithDb(async db => {
            Assert.False((await db.Products.SingleAsync(p => p.Id == productId)).Active);
            Assert.Equal(CentExamJson.Write(definition), (await db.ExamVersions.SingleAsync(v => v.Id == id)).DefinitionJson);
        });
        var configuration = await Json(await f.Client.GetAsync($"{root}/assessment/exam-versions/{id}/configuration"));
        Assert.True(configuration.GetProperty("packageOnly").GetBoolean());
        var catalog = await Json(await f.Client.GetAsync($"{root}/catalog"));
        var package = Assert.Single(catalog.GetProperty("packages").EnumerateArray());
        Assert.Equal("Priced Simulator", Assert.Single(package.GetProperty("examTitles").EnumerateArray()).GetString());
        (await f.Client.PutAsJsonAsync($"{root}/admin/store-packages/{packageId}", new {
            title = "Simulator package", subjectIds = Array.Empty<string>(), examVersionIds = new[] { id }, active = true,
            plans = new[] { new { months = 1, priceRial = 0 } }
        })).EnsureSuccessStatusCode();
        catalog = await Json(await f.Client.GetAsync($"{root}/catalog"));
        package = Assert.Single(catalog.GetProperty("packages").EnumerateArray());
        Assert.Empty(package.GetProperty("subjectIds").EnumerateArray());
        Assert.True(package.GetProperty("active").GetBoolean());
        Assert.Equal(0, Assert.Single(package.GetProperty("plans").EnumerateArray()).GetProperty("priceRial").GetInt64());
        Assert.Equal(id, Assert.Single(package.GetProperty("examVersionIds").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task Courses_list_their_own_lessons_and_pdf_replacement_preserves_the_published_resource()
    {
        await using var f = await Host.Create();
        f.As("ContentManager");
        var training = new CentTraining { Title = "Course with lessons" };
        var other = new CentTraining { Title = "Other course" };
        var lesson = new CentDocument { TrainingId = training.Id, Title = "Existing PDF", PageCount = 1, SortOrder = 3, Published = true };
        var unrelated = new CentDocument { TrainingId = other.Id, Title = "Other lesson", PageCount = 1 };
        await f.WithDb(async db => {
            db.AddRange(training, other, lesson, unrelated, new CentDocumentPage { DocumentId = lesson.Id, Number = 1, Image = [1] });
            await db.SaveChangesAsync();
        });
        const string admin = "/api/cent/v1/admin";
        var courses = await Json(await f.Client.GetAsync($"{admin}/training-library?search=Existing%20PDF"));
        var course = Assert.Single(courses.GetProperty("items").EnumerateArray());
        Assert.Equal(training.Id, course.GetProperty("id").GetGuid());
        Assert.Equal(1, course.GetProperty("lessonCount").GetInt32());
        var lessons = await Json(await f.Client.GetAsync($"{admin}/resources?trainingId={training.Id}"));
        Assert.Equal(lesson.Id, Assert.Single(lessons.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        var draftInput = new { trainingId = training.Id, title = "Replacement", pageCount = 2, sortOrder = 8, replaceDocumentId = lesson.Id };
        var draft = (await Json(await f.Client.PostAsJsonAsync($"{admin}/documents", draftInput))).GetProperty("id").GetGuid();
        var replacement = new { draftId = draft, title = "Renamed PDF", sortOrder = 8, sections = new[] { new { title = "Second page", startPage = 2 } } };
        var path = $"{admin}/documents/{lesson.Id}/replace";
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync(path, replacement)).StatusCode);
        await f.WithDb(async db => {
            Assert.Equal(new byte[] { 1 }, (await db.Pages.SingleAsync(x => x.DocumentId == lesson.Id)).Image);
            db.Pages.AddRange(new CentDocumentPage { DocumentId = draft, Number = 1, Image = [2] }, new CentDocumentPage { DocumentId = draft, Number = 2, Image = [3] });
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync($"{admin}/documents/{draft}/publish", new { sections = Array.Empty<object>() })).StatusCode);
        var saved = await Json(await f.Client.PostAsJsonAsync(path, replacement));
        Assert.Equal(lesson.Id, saved.GetProperty("id").GetGuid());
        Assert.Equal(8, saved.GetProperty("sortOrder").GetInt32());
        Assert.Equal("Renamed PDF", saved.GetProperty("title").GetString());
        Assert.True(saved.GetProperty("published").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await f.Client.PostAsJsonAsync(path, replacement)).StatusCode);
        await f.WithDb(async db => {
            Assert.False(await db.Documents.AnyAsync(x => x.Id == draft));
            var pages = await db.Pages.Where(x => x.DocumentId == lesson.Id).OrderBy(x => x.Number).ToListAsync();
            Assert.Equal(2, pages.Count);
            Assert.Equal(new byte[] { 2 }, pages[0].Image);
            Assert.Equal(new byte[] { 3 }, pages[1].Image);
            Assert.Equal(2, (await db.Sections.SingleAsync(x => x.DocumentId == lesson.Id)).StartPage);
            db.Notes.Add(new CentNote { DocumentId = lesson.Id, UserId = f.Accounts["STUDENT"].Id, Page = 1 });
            await db.SaveChangesAsync();
        });
        using var blocked = await f.Client.PostAsJsonAsync($"{admin}/documents", draftInput);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains("یادداشت", (await blocked.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    [Fact]
    public async Task Imported_lesson_uses_replacement_pages_and_retains_its_subject_access()
    {
        await using var f = await Host.Create();
        f.Configuration["Cent:Reader:Enabled"] = "true";
        f.Configuration["Cent:Reader:Subjects"] = "math";
        var training = new CentTraining { Title = "Imported course", Published = true };
        var course = new CentCourse { Code = "math", TrainingId = training.Id };
        var source = new CentSource { Id = Guid.NewGuid(), CourseCode = course.Code, ImportKey = "replace-source", OriginalHtml = "<p>Original HTML</p>" };
        var section = new CentSourceSection { Id = CurriculumIdentity.Id("section:replace-lesson"), SourceId = source.Id,
            ImportKey = "replace-lesson", Heading = "Original section", Text = "Original HTML" };
        var lesson = new CentDocument { SourceId = source.Id, TrainingId = training.Id, Title = "Imported lesson", PageCount = 1, Published = true };
        var syllabus = new CentSyllabusRevision { Id = "replacement-test-syllabus" };
        var release = new CurriculumRelease("replacement-test-release", syllabus.Id, "", DateTimeOffset.UtcNow,
            [], [], [new("lesson", section.ImportKey, course.Code, "", "", "fa", "academically-reviewed")], [], [], []);
        var user = f.Accounts["STUDENT"].Id;
        var product = new CentProduct { TrainingId = training.Id, Kind = "SUBJECT", PriceRial = 100 };
        var order = new CentOrder { UserId = user, ProductId = product.Id, RequestId = Guid.NewGuid(), Kind = "SUBJECT_ORDER", Status = "PAID", AmountRial = 100 };
        var entitlement = new CentEntitlement { UserId = user, OrderId = order.Id, Kind = "SUBJECT_ORDER" };
        await f.WithDb(async db => {
            db.AddRange(training, course, source, section, lesson, syllabus, product, order, entitlement,
                new CentCurriculumRevision { Id = release.Id, SyllabusRevisionId = syllabus.Id, PackageHash = "replacement-test",
                    PayloadJson = JsonSerializer.Serialize(release, CurriculumReleases.Json) },
                new CentSubjectAccess { OrderId = order.Id, EntitlementId = entitlement.Id, UserId = user, SubjectId = course.Code,
                    ContentReleaseId = release.Id, StartsAt = DateTimeOffset.UtcNow.AddDays(-1), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) },
                new CentDocumentPage { DocumentId = lesson.Id, Number = 1, Image = [1] });
            await db.SaveChangesAsync();
        });

        var reader = $"/api/cent/v1/documents/{lesson.Id}";
        f.As("STUDENT");
        Assert.Equal(source.Id, (await Json(await f.Client.GetAsync(reader))).GetProperty("document").GetProperty("sourceId").GetGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(reader + "/pages/1")).StatusCode);

        const string admin = "/api/cent/v1/admin";
        f.As("ContentManager");
        var draft = (await Json(await f.Client.PostAsJsonAsync(admin + "/documents",
            new { trainingId = training.Id, title = lesson.Title, pageCount = 1, sortOrder = 0, replaceDocumentId = lesson.Id }))).GetProperty("id").GetGuid();
        byte[] replacementPage = [82, 73, 70, 70, 12, 0, 0, 0, 87, 69, 66, 80, 0, 0, 0, 0, 0, 0, 0, 0];
        using var image = new ByteArrayContent(replacementPage);
        image.Headers.ContentType = new MediaTypeHeaderValue("image/webp");
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.PutAsync($"{admin}/documents/{draft}/pages/1?width=100&height=100", image)).StatusCode);
        await Json(await f.Client.PostAsJsonAsync($"{admin}/documents/{lesson.Id}/replace",
            new { draftId = draft, title = lesson.Title, sortOrder = 0, sections = new[] { new { title = "PDF section", startPage = 1 } } }));
        var resource = await Json(await f.Client.GetAsync($"{admin}/resources/{lesson.Id}"));
        Assert.Equal(JsonValueKind.Null, resource.GetProperty("document").GetProperty("sourceId").ValueKind);
        using var download = await f.Client.GetAsync($"{admin}/resources/{lesson.Id}/download");
        Assert.Equal("application/zip", download.Content.Headers.ContentType?.MediaType);

        f.As("STUDENT");
        var reading = await Json(await f.Client.GetAsync(reader));
        Assert.Equal(JsonValueKind.Null, reading.GetProperty("document").GetProperty("sourceId").ValueKind);
        Assert.Equal("PDF section", Assert.Single(reading.GetProperty("sections").EnumerateArray()).GetProperty("title").GetString());
        using var page = await f.Client.GetAsync(reader + "/pages/1");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal(replacementPage, await page.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(reader + "/source-sections")).StatusCode);
        f.As("FinanceManager");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync(reader + "/pages/1")).StatusCode);
        await f.WithDb(async db => {
            Assert.Equal(source.Id, (await db.Documents.SingleAsync(x => x.Id == lesson.Id)).SourceId);
            Assert.True(await db.SourceSections.AnyAsync(x => x.Id == section.Id));
        });
    }

    [Fact]
    public async Task Resource_downloads_require_content_access_and_return_original_html_or_stored_pages()
    {
        await using var f = await Host.Create();
        const string html = "<!doctype html><html><body><p>محتوای آموزشی</p></body></html>";
        byte[] first = [1, 2, 3], second = [4, 5, 6];
        var training = new CentTraining { Title = "Training" };
        var course = new CentCourse { Code = "math", Title = "Mathematics" };
        var source = new CentSource { Id = Guid.NewGuid(), CourseCode = course.Code, ImportKey = "download-fixture", OriginalHtml = html };
        var original = new CentDocument { TrainingId = training.Id, SourceId = source.Id, PageCount = 1, Published = true };
        var upload = new CentDocument { TrainingId = training.Id, PageCount = 2, Published = true };
        var empty = new CentDocument { TrainingId = training.Id, PageCount = 1 };
        await f.WithDb(async db => {
            db.AddRange(training, course, source, original, upload, empty,
                new CentDocumentPage { DocumentId = upload.Id, Number = 2, Image = second },
                new CentDocumentPage { DocumentId = upload.Id, Number = 1, Image = first });
            await db.SaveChangesAsync();
        });
        string PathFor(Guid id) => $"/api/cent/v1/admin/resources/{id}/download";
        f.As(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.GetAsync(PathFor(original.Id))).StatusCode);
        f.As("FinanceManager");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync(PathFor(original.Id))).StatusCode);
        f.As("ContentManager");
        using var imported = await f.Client.GetAsync(PathFor(original.Id));
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        Assert.Equal("attachment", imported.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("text/html", imported.Content.Headers.ContentType?.MediaType);
        Assert.True(imported.Headers.CacheControl?.NoStore);
        Assert.Equal(html, await imported.Content.ReadAsStringAsync());

        using var archived = await f.Client.GetAsync(PathFor(upload.Id));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.Equal("attachment", archived.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("application/zip", archived.Content.Headers.ContentType?.MediaType);
        using var archive = new ZipArchive(await archived.Content.ReadAsStreamAsync());
        Assert.Equal(new[] { "page-001.webp", "page-002.webp" }, archive.Entries.Select(x => x.FullName));
        for (var i = 0; i < archive.Entries.Count; i++) {
            using var page = archive.Entries[i].Open();
            using var data = new MemoryStream();
            await page.CopyToAsync(data);
            Assert.Equal(i == 0 ? first : second, data.ToArray());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(PathFor(empty.Id))).StatusCode);
        await f.WithDb(async db => Assert.Equal(2, await db.Audit.CountAsync(x => x.Action == "ADMIN_RESOURCE_DOWNLOAD")));
    }

    [Fact]
    public async Task Admin_displays_verified_mobile_and_hides_synthetic_email_for_existing_accounts()
    {
        await using var f = await Host.Create();
        const string phone = "+989123456789";
        const string placeholder = "mobile-legacy@accounts.itatest.invalid";
        var student = f.Accounts["STUDENT"].Id;
        var product = new CentProduct { Kind = "SUBSCRIPTION", Title = "Plan", PriceRial = 100, DurationDays = 30 };
        var order = new CentOrder { UserId = student, ProductId = product.Id, RequestId = Guid.NewGuid(), Kind = product.Kind, Title = product.Title, AmountRial = product.PriceRial };
        await f.WithDb(async db => {
            var user = await db.Users.SingleAsync(x => x.Id == student);
            user.Email = placeholder;
            user.NormalizedEmail = placeholder.ToUpperInvariant();
            user.Phone = phone;
            user.PhoneVerifiedAt = DateTimeOffset.UtcNow;
            db.AddRange(product, order,
                new CentEntitlement { UserId = student, OrderId = order.Id, Kind = "SUBSCRIPTION", ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
            await db.SaveChangesAsync();
        });

        const string admin = "/api/cent/v1/admin";
        var localDigits = Uri.EscapeDataString("۰۹۱۲۳۴۵۶۷۸۹");
        f.As("UserManager");
        var users = await Json(await f.Client.GetAsync($"{admin}/users?search={localDigits}"));
        var account = Assert.Single(users.GetProperty("items").EnumerateArray());
        Assert.Equal(phone, account.GetProperty("phone").GetString());
        Assert.Equal("", account.GetProperty("email").GetString());
        Assert.True(account.GetProperty("verifiedIdentity").GetBoolean());
        var detail = (await Json(await f.Client.GetAsync($"{admin}/users/{student}"))).GetProperty("user");
        Assert.Equal(phone, detail.GetProperty("phone").GetString());
        Assert.Equal("", detail.GetProperty("email").GetString());
        var emailAccount = (await Json(await f.Client.GetAsync($"{admin}/users/{f.Accounts["SuperAdmin"].Id}"))).GetProperty("user");
        Assert.Equal("SuperAdmin@example.invalid", emailAccount.GetProperty("email").GetString());
        Assert.Equal(JsonValueKind.Null, emailAccount.GetProperty("phone").ValueKind);

        f.As("FinanceManager");
        foreach (var path in new[] { "orders", "subscriptions" }) {
            var list = await Json(await f.Client.GetAsync($"{admin}/{path}?search={localDigits}"));
            var row = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal(phone, row.GetProperty("userPhone").GetString());
            Assert.Equal("", row.GetProperty("userEmail").GetString());
        }
        var buyer = (await Json(await f.Client.GetAsync($"{admin}/orders/{order.Id}"))).GetProperty("order");
        Assert.Equal(phone, buyer.GetProperty("userPhone").GetString());
    }

    [Fact]
    public async Task User_deletion_identifies_related_orders_and_edits_persist()
    {
        await using var f = await Host.Create();
        var student = f.Accounts["STUDENT"].Id;
        var product = new CentProduct { Title = "Subscription", Kind = "SUBSCRIPTION", DurationDays = 30, PriceRial = 100 };
        var order = new CentOrder { UserId = student, ProductId = product.Id, Kind = product.Kind, Status = "FAILED", Title = "Original", RequestId = Guid.NewGuid(), AmountRial = 100 };
        await f.WithDb(async db => { db.AddRange(product, order); await db.SaveChangesAsync(); });
        const string admin = "/api/cent/v1/admin";
        f.As("UserManager");
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.PutAsJsonAsync($"{admin}/users/{student}", new { name = "نام تازه" })).StatusCode);
        Assert.Equal("نام تازه", (await Json(await f.Client.GetAsync($"{admin}/users/{student}"))).GetProperty("user").GetProperty("name").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.DeleteAsync($"{admin}/orders/{order.Id}")).StatusCode);
        await Blocked($"{admin}/users/{student}", "سفارش‌های خرید");

        f.As("FinanceManager");
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.DeleteAsync($"{admin}/products/{product.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.PutAsJsonAsync($"{admin}/orders/{order.Id}", new { title = "عنوان تازه" })).StatusCode);
        Assert.Equal("عنوان تازه", (await Json(await f.Client.GetAsync($"{admin}/orders/{order.Id}"))).GetProperty("order").GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.DeleteAsync($"{admin}/orders/{order.Id}")).StatusCode);
        f.As("UserManager");
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.DeleteAsync($"{admin}/users/{student}")).StatusCode);
        await f.WithDb(async db => {
            Assert.False(await db.Users.AnyAsync(x => x.Id == student));
            Assert.False(await db.Sessions.AnyAsync(x => x.UserId == student));
            Assert.Contains(await db.Audit.ToListAsync(), x => x.EntityId == student && x.Action == "DELETE_USER");
        });

        async Task Blocked(string path, string relation)
        {
            using var response = await f.Client.DeleteAsync(path);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("delete_blocked", problem.GetProperty("code").GetString());
            Assert.Contains(relation, problem.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task Resource_deletion_preserves_linked_student_notes_and_training()
    {
        await using var f = await Host.Create();
        var training = new CentTraining { Title = "Training" };
        var document = new CentDocument { Title = "Lesson", TrainingId = training.Id, PageCount = 1, Published = true };
        var note = new CentNote { DocumentId = document.Id, UserId = f.Accounts["STUDENT"].Id, Page = 1, Body = "Student note" };
        await f.WithDb(async db => { db.AddRange(training, document, note); await db.SaveChangesAsync(); });
        f.As("ContentManager");
        var path = $"/api/cent/v1/admin/resources/{document.Id}";
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.PutAsJsonAsync(path, new { title = "Updated", sortOrder = 7 })).StatusCode);
        Assert.Equal("Updated", (await Json(await f.Client.GetAsync(path))).GetProperty("document").GetProperty("title").GetString());
        using var related = await f.Client.DeleteAsync($"/api/cent/v1/admin/documents/{document.Id}");
        Assert.Equal(HttpStatusCode.Conflict, related.StatusCode);
        Assert.Contains("یادداشت‌های دانشجویان", (await related.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.DeleteAsync($"/api/cent/v1/admin/trainings/{training.Id}")).StatusCode);
        await f.WithDb(async db => Assert.True(await db.Notes.AnyAsync(x => x.Id == note.Id)));
    }

    [Fact]
    public async Task Admin_content_setting_persists_and_delete_restores_configured_default()
    {
        await using var f = await Host.Create();
        f.Configuration["Cent:MaxContentStorageBytes"] = "2097152";
        const string settings = "/api/cent/v1/admin/settings";
        const string storage = settings + "/content-storage";
        var input = new { maxContentStorageBytes = 1048576 };
        f.As("ContentManager");
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PutAsJsonAsync(storage, input)).StatusCode);
        f.As("SuperAdmin");
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(storage, new { maxContentStorageBytes = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.PutAsJsonAsync(storage, input)).StatusCode);
        var customized = await Json(await f.Client.GetAsync(settings));
        Assert.Equal(input.maxContentStorageBytes, customized.GetProperty("maxContentStorageBytes").GetInt32());
        Assert.True(customized.GetProperty("storageOverridden").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await f.Client.DeleteAsync(storage)).StatusCode);
        var restored = await Json(await f.Client.GetAsync(settings));
        Assert.Equal(2097152, restored.GetProperty("maxContentStorageBytes").GetInt32());
        Assert.False(restored.GetProperty("storageOverridden").GetBoolean());
        await f.WithDb(async db => Assert.Empty(await db.Set<CentAdminSetting>().ToListAsync()));
    }

    [Fact]
    public async Task Every_admin_route_denies_anonymous_and_students_and_never_leaks_secrets()
    {
        await using var f = await Host.Create();
        string[] paths = ["access", "overview", "users", "orders", "discounts", "subscriptions", "resources", "question-bank", "assessments", "curriculum", "reports", "roles", "settings", "audit", "trainings", "questions/"];
        foreach (var path in paths) {
            f.As(null); Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.GetAsync("/api/cent/v1/admin/" + path)).StatusCode);
            f.As("STUDENT"); Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync("/api/cent/v1/admin/" + path)).StatusCode);
        }
        f.As("SuperAdmin");
        foreach (var path in paths) {
            var response = await f.Client.GetAsync("/api/cent/v1/admin/" + path); response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(); Assert.DoesNotContain("passwordHash", text); Assert.DoesNotContain("tokenHash", text); Assert.DoesNotContain("googleSubject", text);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
    }
    [Theory]
    [InlineData("UserManager", "users", "orders")]
    [InlineData("ContentManager", "resources", "users")]
    [InlineData("ExamManager", "question-bank", "resources")]
    [InlineData("FinanceManager", "orders", "question-bank")]
    public async Task Granular_roles_are_enforced_by_actual_session_policy(string role, string allowed, string forbidden)
    {
        await using var f = await Host.Create(); f.As(role);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync("/api/cent/v1/admin/" + allowed)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync("/api/cent/v1/admin/" + forbidden)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PutAsJsonAsync($"/api/cent/v1/admin/users/{f.Accounts["STUDENT"].Id}/role", new { role = "SuperAdmin", confirm = true })).StatusCode);
        var overview = await Json(await f.Client.GetAsync("/api/cent/v1/admin/overview"));
        Assert.Equal(role == "FinanceManager" ? JsonValueKind.Object : JsonValueKind.Null, overview.GetProperty("finance").ValueKind);
        Assert.Equal(role == "FinanceManager" ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
            (await f.Client.PostAsJsonAsync("/api/cent/v1/admin/subject-offers/prepare", new { })).StatusCode);
    }
    [Fact]
    public async Task Roles_cannot_be_self_assigned_unverified_or_silently_stale_and_changes_are_audited()
    {
        await using var f = await Host.Create(); f.As("SuperAdmin");
        const string phone = "+989123456789";
        await f.WithDb(async db => {
            var actor = await db.Users.SingleAsync(u => u.Id == f.Accounts["SuperAdmin"].Id);
            actor.Phone = phone;
            actor.PhoneVerifiedAt = DateTimeOffset.UtcNow;
            db.Audit.Add(new CentAuditEvent { ActorId = Guid.NewGuid(), Action = "REMOVED_ACTOR" });
            await db.SaveChangesAsync();
        });
        var target = f.Accounts["ContentManager"].Id;
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync($"/api/cent/v1/admin/users/{f.Accounts["SuperAdmin"].Id}/role", new { role = "STUDENT", confirm = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync($"/api/cent/v1/admin/users/{f.Accounts["STUDENT"].Id}/role", new { role = "SuperAdmin", confirm = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync($"/api/cent/v1/admin/users/{target}/role", new { role = "FinanceManager", confirm = false })).StatusCode);
        (await f.Client.PutAsJsonAsync($"/api/cent/v1/admin/users/{target}/role", new { role = "FinanceManager", confirm = true })).EnsureSuccessStatusCode();
        var events = (await Json(await f.Client.GetAsync("/api/cent/v1/admin/audit"))).GetProperty("items");
        var change = Assert.Single(events.EnumerateArray(), entry => entry.GetProperty("action").GetString() == "ROLE_OK:ContentManager>FinanceManager");
        Assert.Equal("SuperAdmin Fixture", change.GetProperty("actorName").GetString());
        Assert.Equal(phone, change.GetProperty("actorPhone").GetString());
        var oldEvent = Assert.Single(events.EnumerateArray(), entry => entry.GetProperty("action").GetString() == "REMOVED_ACTOR");
        Assert.Equal(JsonValueKind.Null, oldEvent.GetProperty("actorName").ValueKind);
        Assert.Equal(JsonValueKind.Null, oldEvent.GetProperty("actorPhone").ValueKind);
        f.As("ContentManager"); Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync("/api/cent/v1/admin/resources")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync("/api/cent/v1/admin/orders")).StatusCode);
        await f.WithDb(async db => Assert.Contains(await db.Audit.ToListAsync(), a => a.ActorId == f.Accounts["SuperAdmin"].Id && a.EntityId == target && a.Action == "ROLE_OK:ContentManager>FinanceManager"));
    }
    [Fact]
    public async Task Bootstrap_requires_secret_exact_verified_identity_and_no_existing_superadmin()
    {
        await using var f = await Host.Create(initialSuper: false); var target = f.Accounts["ExamManager"].Id;
        f.Configuration["Cent:BootstrapUserId"] = target.ToString();
        f.As(null); Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.PostAsJsonAsync("/api/cent/v1/auth/bootstrap", new { })).StatusCode);
        f.As("ExamManager"); Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PostAsJsonAsync("/api/cent/v1/auth/bootstrap", new { })).StatusCode);
        f.Client.DefaultRequestHeaders.Add("X-Cent-Bootstrap", new string('s',64));
        f.As("ContentManager"); Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PostAsJsonAsync("/api/cent/v1/auth/bootstrap", new { })).StatusCode);
        f.As("ExamManager"); (await f.Client.PostAsJsonAsync("/api/cent/v1/auth/bootstrap", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync("/api/cent/v1/auth/bootstrap", new { })).StatusCode);
        await f.WithDb(async db => { Assert.Equal("SuperAdmin", (await db.Users.SingleAsync(u => u.Id == target)).Role); Assert.Single(await db.Audit.Where(a => a.Action == "BOOTSTRAP_SUPERADMIN_OK").ToListAsync()); });
    }
    [Fact]
    public async Task Lists_are_bounded_and_metrics_are_persisted()
    {
        await using var f = await Host.Create(); f.As("SuperAdmin"); var training = new CentTraining { Title = "Resource", Published = true };
        await f.WithDb(async db => { db.Trainings.Add(training); db.Documents.Add(new() { TrainingId = training.Id, Title = "Published document", PageCount = 1, Published = true });
            for (var i=0; i<55; i++) db.Users.Add(new() { Name = "Paged", Email = $"paged{i}@example.invalid", NormalizedEmail = $"PAGED{i}@EXAMPLE.INVALID" }); await db.SaveChangesAsync(); });
        var users = await Json(await f.Client.GetAsync("/api/cent/v1/admin/users?size=1000&search=paged")); Assert.Equal(50, users.GetProperty("items").GetArrayLength()); Assert.Equal(55, users.GetProperty("total").GetInt32());
        var next = await Json(await f.Client.GetAsync("/api/cent/v1/admin/users?size=50&page=2&search=paged")); Assert.Equal(5,next.GetProperty("items").GetArrayLength());
        var overview = await Json(await f.Client.GetAsync("/api/cent/v1/admin/overview")); Assert.Equal(1,overview.GetProperty("publishedResources").GetInt32());
        var report = await Json(await f.Client.GetAsync("/api/cent/v1/admin/reports?days=900")); Assert.Equal(90,report.GetProperty("days").GetInt32());
        await f.WithDb(async db => await db.Sessions.Where(s => s.UserId == f.Accounts["SuperAdmin"].Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        Assert.Equal(HttpStatusCode.Unauthorized,(await f.Client.GetAsync("/api/cent/v1/admin/overview")).StatusCode);
    }

    [Fact]
    public async Task Admin_can_edit_published_manual_questions_with_three_or_more_options()
    {
        await using var f = await Host.Create();
        f.As("SuperAdmin");
        var course = new CentCourse { Code = "statistics", Title = "Statistics" };
        var source = new CentSource { Id = Guid.NewGuid(), CourseCode = course.Code, ImportKey = "statistics:source" };
        var chapter = new CentChapter { Id = Guid.NewGuid(), SourceId = source.Id, CourseCode = course.Code, ImportKey = "statistics:chapter" };
        var topic = new CentTopic { Id = Guid.NewGuid(), ChapterId = chapter.Id, CourseCode = course.Code, ImportKey = "statistics:topic", Title = "Probability" };
        await f.WithDb(async db => {
            db.AddRange(course, source, chapter, topic, new CentCourse { Code = "math", Title = "Mathematics" });
            await db.SaveChangesAsync();
        });
        var directory = await Json(await f.Client.GetAsync("/api/cent/v1/courses?includeTopics=true"));
        Assert.Contains(directory.GetProperty("courses").EnumerateArray(), item => item.GetProperty("title").GetString() == course.Title);
        Assert.Equal(course.Code, Assert.Single(directory.GetProperty("topics").EnumerateArray()).GetProperty("courseCode").GetString());
        var id = Guid.NewGuid();
        var path = $"/api/cent/v1/admin/questions/{id}";
        var input = new { subject = course.Code, topicId = topic.Id, topic = "Manual", difficulty = "easy", text = "Question",
            options = new[] { "A", "B", "C" }, correctAnswer = 0, explanation = "Explanation", kind = "diagnostic", active = true };
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(path, input with { options = ["A", "B"] })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(path, input with { options = ["A", "B", " "] })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(path, input with { subject = "math" })).StatusCode);
        (await f.Client.PutAsJsonAsync(path, input)).EnsureSuccessStatusCode();
        var edited = input with { text = "Changed", options = ["A", "B", "C", "D", "E", "F", "G"], correctAnswer = 6, kind = "simulator" };
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(path, edited with { correctAnswer = 7 })).StatusCode);
        (await f.Client.PutAsJsonAsync(path, edited)).EnsureSuccessStatusCode();
        var imported = new CentQuestion { Id = Guid.NewGuid(), ImportKey = "released-question", Subject = "math", Text = "Released", Active = true };
        await f.WithDb(async db => {
            var saved = await db.Questions.SingleAsync(q => q.Id == id);
            Assert.Equal(edited.text, saved.Text);
            Assert.Equal(edited.options, JsonSerializer.Deserialize<string[]>(saved.OptionsJson));
            Assert.Equal(edited.correctAnswer, saved.CorrectAnswer);
            Assert.Equal(edited.kind, saved.Kind);
            Assert.Equal(topic.Id, saved.TopicId);
            Assert.Equal(topic.Title, saved.Topic);
            db.Questions.Add(imported);
            await db.SaveChangesAsync();
        });
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PutAsJsonAsync($"/api/cent/v1/admin/questions/{imported.Id}", edited)).StatusCode);
    }

    [Theory]
    [InlineData("free")]
    [InlineData("paid")]
    [InlineData("paid-no-payment")]
    [InlineData("paid-discount")]
    [InlineData("subscription")]
    public async Task Admin_can_publish_bank_exams_with_the_selected_access_mode(string mode)
    {
        await using var f = await Host.Create(examsEnabled: true);
        var noPayment = mode == "paid-no-payment";
        var discounted = mode == "paid-discount";
        if (noPayment) f.Configuration["Cent:Payments:AllowDevelopmentMock"] = "false";
        const string admin = "/api/cent/v1/admin";
        const string drafts = admin + "/assessment-drafts";
        const string publicExams = "/api/cent/v1/assessment/exam-versions";
        const string attempts = "/api/cent/v1/assessment/mock-attempts";
        var course = new CentCourse { Code = "statistics", Title = "Statistics" };
        var source = new CentSource { Id = Guid.NewGuid(), CourseCode = course.Code, ImportKey = "statistics:source" };
        var chapter = new CentChapter { Id = Guid.NewGuid(), SourceId = source.Id, CourseCode = course.Code, ImportKey = "statistics:chapter" };
        var topic = new CentTopic { Id = Guid.NewGuid(), ChapterId = chapter.Id, CourseCode = course.Code, ImportKey = "statistics:topic", Title = "Probability" };
        var bank = new CentQuestion { Subject = course.Code, TopicId = topic.Id, Topic = "Previous topic name", Kind = "simulator",
            Text = "Bank original", OptionsJson = "[\"A\",\"B\",\"C\"]", CorrectAnswer = 1, ImageFile = SampleImage };
        var wrongKind = new CentQuestion { Subject = bank.Subject, TopicId = topic.Id, Topic = topic.Title, Kind = "diagnostic",
            Text = bank.Text, OptionsJson = bank.OptionsJson, CorrectAnswer = bank.CorrectAnswer, Active = true };
        var plan = new CentProduct { Title = "Subscription fixture", Kind = "SUBSCRIPTION", PriceRial = 100_000, DurationDays = 30 };
        await f.WithDb(async db => { db.AddRange(course, source, chapter, topic, bank, wrongKind, plan); await db.SaveChangesAsync(); });
        f.As("ExamManager");

        var templates = await Json(await f.Client.GetAsync(admin + "/assessment-templates/"));
        var mock = templates.EnumerateArray().Single(t => t.GetProperty("kind").GetString() == "simulator");
        Assert.Equal(new[] { 10, 15, 15, 10, 10, 5 }, mock.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("questionCount").GetInt32()));
        Assert.Equal(new[] { 30, 30, 30, 20, 20, 10 }, mock.GetProperty("sections").EnumerateArray().Select(s => s.GetProperty("durationMinutes").GetInt32()));
        var template = await Json(await f.Client.PutAsJsonAsync(admin + "/assessment-templates/simulator",
            new { kind = "simulator", revision = 0, sections = new[] { new { subjectId = course.Code, topicId = topic.Id, questionCount = 1, durationMinutes = 12 } } }));
        var input = new { requestId = Guid.NewGuid(), label = "Custom exam", kind = "simulator",
            templateRevision = template.GetProperty("revision").GetInt32(),
            sections = new[] { new { subjectId = course.Code, questionIds = new[] { bank.Id } } } };
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(drafts + "/preview",
            input with { sections = [new { subjectId = course.Code, questionIds = Array.Empty<Guid>() }] })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync(drafts + "/preview",
            input with { sections = [new { subjectId = course.Code, questionIds = new[] { wrongKind.Id } }] })).StatusCode);
        var preview = await Json(await f.Client.PostAsJsonAsync(drafts + "/preview", input));
        Assert.Equal("Bank original", preview.GetProperty("questions")[0].GetProperty("text").GetString());
        Assert.Equal(12, preview.GetProperty("durationMinutes").GetInt32());
        var created = await Json(await f.Client.PostAsJsonAsync(drafts, input));
        var id = created.GetProperty("id").GetString();
        Assert.Equal(id, (await Json(await f.Client.PostAsJsonAsync(drafts, input))).GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync($"{publicExams}/{id}/configuration")).StatusCode);
        var paid = mode is "paid" or "paid-no-payment" or "paid-discount";
        var subscription = mode == "subscription";
        (await f.Client.PostAsJsonAsync($"{drafts}/{id}/publish", new {
            revision = created.GetProperty("revision").GetInt32(), priceRial = paid ? 200_000 : 0,
            discountPriceRial = paid ? (int?)150_000 : null, subscriptionOnly = subscription,
        })).EnsureSuccessStatusCode();

        if (mode == "free") {
            var other = await Json(await f.Client.PostAsJsonAsync(drafts, input with { requestId = Guid.NewGuid() }));
            var otherId = other.GetProperty("id").GetString();
            var linked = await Json(await f.Client.PostAsJsonAsync(drafts, input with { requestId = Guid.NewGuid() }));
            var linkedId = linked.GetProperty("id").GetString();
            var updatedTemplate = await Json(await f.Client.PutAsJsonAsync(admin + "/assessment-templates/simulator", new {
                kind = "simulator", revision = 1, sections = new[] {
                    new { subjectId = course.Code, topicId = topic.Id, questionCount = 2, durationMinutes = 27 }
                }
            }));
            Assert.Equal(2, updatedTemplate.GetProperty("revision").GetInt32());
            var templatesAfterEdit = await Json(await f.Client.GetAsync(admin + "/assessment-templates/"));
            var simulator = templatesAfterEdit.EnumerateArray().Single(t => t.GetProperty("kind").GetString() == "simulator");
            Assert.Equal(2, simulator.GetProperty("sections")[0].GetProperty("questionCount").GetInt32());
            Assert.Equal(27, simulator.GetProperty("sections")[0].GetProperty("durationMinutes").GetInt32());
            var config = await Json(await f.Client.GetAsync($"{publicExams}/{id}/configuration"));
            Assert.Equal(1, config.GetProperty("totalQuestions").GetInt32());
            Assert.Equal(720, config.GetProperty("totalDurationSeconds").GetInt32());
            await f.WithDb(async db => {
                var stored = await db.ExamVersions.SingleAsync(v => v.Id == id);
                Assert.Equal("{}", stored.DefinitionJson);
                Assert.Null(stored.DurationMinutes);
                var section = await db.Set<CentExamVersionSection>().SingleAsync(s => s.ExamVersionId == id);
                Assert.Equal(12, section.DurationMinutes);
                Assert.Null(section.RequiredQuestionCount);
            });
            f.As("STUDENT");
            var oldRun = await Json(await f.Client.PostAsJsonAsync(attempts, new { requestId = Guid.NewGuid(), examVersionId = id, configurationRevision = id }));
            var oldId = oldRun.GetProperty("attemptId").GetGuid();
            f.As("ExamManager");
            await f.WithDb(async db => {
                (await db.Questions.FindAsync(bank.Id))!.ImportKey = "shared-imported-question";
                await db.SaveChangesAsync();
            });
            var otherRevision = other.GetProperty("revision").GetInt32();
            var editPath = $"{drafts}/questions/{bank.Id}";
            var shared = new { scope = "shared", copyId = (Guid?)null, text = "Edited bank question", options = new[] { "A", "B", "D" },
                correctAnswer = 2, explanation = "Shared answer", examId = otherId, revision = otherRevision,
                image = new QuestionImageInput(ReplacementImage) };
            var update = await Json(await f.Client.PutAsJsonAsync(editPath, shared));
            Assert.Equal(otherRevision, update.GetProperty("revision").GetInt32());
            var copyId = Guid.NewGuid();
            var copy = shared with { scope = "copy", copyId = copyId,
                revision = otherRevision, text = "Question for one draft", correctAnswer = 0, image = new QuestionImageInput(null) };
            Assert.Equal(copyId, (await Json(await f.Client.PutAsJsonAsync(editPath, copy))).GetProperty("id").GetGuid());
            Assert.Equal(copyId, (await Json(await f.Client.PutAsJsonAsync(editPath, copy))).GetProperty("id").GetGuid());
            async Task<JsonElement> Selected(string? exam) => (await Json(await f.Client.GetAsync($"{admin}/assessments/{exam}")))
                .GetProperty("draft").GetProperty("questions")[0];
            Assert.Equal("Question for one draft", (await Selected(otherId)).GetProperty("text").GetString());
            Assert.Equal("Edited bank question", (await Selected(linkedId)).GetProperty("text").GetString());
            Assert.Equal("Edited bank question", (await Selected(id)).GetProperty("text").GetString());
            var final = await Selected(otherId);
            Assert.Equal(copyId, final.GetProperty("bankQuestionId").GetGuid());
            Assert.Equal(0, final.GetProperty("correctAnswer").GetInt32());
            Assert.Equal(JsonValueKind.Null, final.GetProperty("imageFile").ValueKind);
            Assert.Equal(bank.Id, (await Selected(linkedId)).GetProperty("bankQuestionId").GetGuid());
            await f.WithDb(async db => {
                Assert.Equal("Edited bank question", (await db.Questions.FindAsync(bank.Id))!.Text);
                Assert.Equal("shared-imported-question", (await db.Questions.FindAsync(bank.Id))!.ImportKey);
                Assert.False((await db.Questions.FindAsync(copyId))!.Active);
                var stored = JsonDocument.Parse((await db.ExamVersions.FindAsync(otherId))!.DefinitionJson).RootElement;
                Assert.False(stored.TryGetProperty("questions", out _));
                Assert.False(stored.TryGetProperty("questionIds", out _));
                Assert.Equal(copyId, (await db.Set<CentExamVersionQuestion>().SingleAsync(q => q.ExamVersionId == otherId)).QuestionId);
            });
            f.As("STUDENT");
            var oldContent = await Json(await f.Client.GetAsync($"{attempts}/{oldId}/active-section"));
            Assert.Equal("Bank original", oldContent.GetProperty("questions")[0].GetProperty("stem").GetString());
            Assert.Equal(SampleImage, oldContent.GetProperty("questions")[0].GetProperty("imageFile").GetString());
            (await f.Client.PostAsJsonAsync($"{attempts}/{oldId}/complete", new { commandId = Guid.NewGuid(),
                sectionId = oldRun.GetProperty("activeSection").GetProperty("sectionId").GetGuid(),
                expectedRevision = oldRun.GetProperty("revision").GetInt32(), confirmForfeitRemainingTime = true })).EnsureSuccessStatusCode();
        }

        f.As("STUDENT");
        var request = new { requestId = Guid.NewGuid(), examVersionId = id, configurationRevision = id };
        if (subscription) {
            Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync($"{publicExams}/{id}/configuration")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PostAsJsonAsync(attempts, request)).StatusCode);
            var versions = (await Json(await f.Client.GetAsync(publicExams))).GetProperty("versions");
            Assert.DoesNotContain(versions.EnumerateArray(), v => v.GetProperty("examVersionId").GetString() == id);
            await f.WithDb(async db => {
                var user = f.Accounts["STUDENT"].Id;
                var order = new CentOrder { UserId = user, ProductId = plan.Id, RequestId = Guid.NewGuid(),
                    Title = plan.Title, Kind = plan.Kind, DurationDays = plan.DurationDays, AmountRial = plan.PriceRial, Status = "PAID" };
                db.AddRange(order, new CentEntitlement { UserId = user, OrderId = order.Id, Kind = plan.Kind,
                    StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1), ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
                await db.SaveChangesAsync();
            });
        }
        if (paid) {
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PostAsJsonAsync(attempts, request)).StatusCode);
            JsonElement purchase;
            if (discounted) {
                f.As("FinanceManager");
                var createdCode = await Json(await f.Client.PostAsJsonAsync(admin + "/discounts", new { value = 100, percentage = true, userLimit = 1 }));
                var code = createdCode.GetProperty("code").GetString();
                Assert.Equal(code, Assert.Single((await Json(await f.Client.GetAsync(admin + "/discounts"))).EnumerateArray()).GetProperty("code").GetString());
                f.As("STUDENT");
                var discountPreview = await Json(await f.Client.PostAsJsonAsync($"{publicExams}/{id}/discount", new { code }));
                Assert.Equal(0, discountPreview.GetProperty("payableRial").GetInt32());
                purchase = await Json(await f.Client.PostAsJsonAsync($"{publicExams}/{id}/checkout", new {
                    discountToken = discountPreview.GetProperty("discountToken").GetString()
                }));
                f.As("FinanceManager");
                Assert.Empty((await Json(await f.Client.GetAsync(admin + "/discounts"))).EnumerateArray());
                f.As("STUDENT");
            } else purchase = await Json(await f.Client.PostAsync($"{publicExams}/{id}/checkout", null));
            if (noPayment || discounted) Assert.Equal("NO_PAYMENT", purchase.GetProperty("provider").GetString());
            Assert.Equal(discounted ? 0 : 150_000, purchase.GetProperty("amountRial").GetInt32());
            Assert.Equal("PAID", purchase.GetProperty("status").GetString());
            var access = await Json(await f.Client.GetAsync($"{publicExams}/{id}/access"));
            request = request with { requestId = access.GetProperty("orderId").GetGuid() };
        }
        var listed = (await Json(await f.Client.GetAsync(publicExams))).GetProperty("versions");
        Assert.Contains(listed.EnumerateArray(), v => v.GetProperty("examVersionId").GetString() == id);
        var state = await Json(await f.Client.PostAsJsonAsync(attempts, request));
        var attempt = state.GetProperty("attemptId").GetGuid();
        var section = state.GetProperty("activeSection");
        Assert.Equal(720, section.GetProperty("durationSeconds").GetInt32());
        Assert.Equal(12, (section.GetProperty("deadline").GetDateTimeOffset() - state.GetProperty("serverNow").GetDateTimeOffset()).TotalMinutes);
        var content = await Json(await f.Client.GetAsync($"{attempts}/{attempt}/active-section"));
        var question = Assert.Single(content.GetProperty("questions").EnumerateArray());
        if (paid) {
            var access = await Json(await f.Client.GetAsync($"{publicExams}/{id}/access"));
            Assert.Equal(attempt, access.GetProperty("activeAttemptId").GetGuid());
            Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsync($"{publicExams}/{id}/checkout", null)).StatusCode);
        }
        Assert.Equal(bank.Id, question.GetProperty("questionId").GetGuid());
        if (mode == "free") Assert.Equal("Edited bank question", question.GetProperty("stem").GetString());
        var expectedImage = mode == "free" ? ReplacementImage : SampleImage;
        Assert.Equal(expectedImage, question.GetProperty("imageFile").GetString());
        Assert.False(question.TryGetProperty("correctOptionId", out _));
        (await f.Client.PostAsJsonAsync($"{attempts}/{attempt}/complete", new {
            commandId = Guid.NewGuid(), sectionId = section.GetProperty("sectionId").GetGuid(),
            expectedRevision = state.GetProperty("revision").GetInt32(), confirmForfeitRemainingTime = true,
        })).EnsureSuccessStatusCode();

        if (paid) {
            var access = await Json(await f.Client.GetAsync($"{publicExams}/{id}/access"));
            Assert.Equal(JsonValueKind.Null, access.GetProperty("orderId").ValueKind);
            Assert.Equal(JsonValueKind.Null, access.GetProperty("activeAttemptId").ValueKind);
            Assert.Equal(attempt, (await Json(await f.Client.PostAsJsonAsync(attempts, request))).GetProperty("attemptId").GetGuid());
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PostAsJsonAsync(attempts, request with { requestId = Guid.NewGuid() })).StatusCode);
            var secondPurchase = await Json(await f.Client.PostAsJsonAsync($"{publicExams}/{id}/checkout", new { }));
            Assert.NotEqual(request.requestId, secondPurchase.GetProperty("id").GetGuid());
            var retake = await Json(await f.Client.PostAsJsonAsync(attempts, new {
                requestId = Guid.NewGuid(), examVersionId = id, configurationRevision = id, retakeOf = attempt
            }));
            var retakeId = retake.GetProperty("attemptId").GetGuid();
            Assert.NotEqual(attempt, retakeId);
            Assert.Equal(attempt, (await Json(await f.Client.GetAsync($"{publicExams}/{id}/access"))).GetProperty("latestResultAttemptId").GetGuid());
            (await f.Client.PostAsJsonAsync($"{attempts}/{retakeId}/complete", new {
                commandId = Guid.NewGuid(), sectionId = retake.GetProperty("activeSection").GetProperty("sectionId").GetGuid(),
                expectedRevision = retake.GetProperty("revision").GetInt32(), confirmForfeitRemainingTime = true,
            })).EnsureSuccessStatusCode();
            Assert.Equal(retakeId, (await Json(await f.Client.GetAsync($"{publicExams}/{id}/access"))).GetProperty("latestResultAttemptId").GetGuid());
            Assert.Equal(attempt, (await Json(await f.Client.GetAsync($"{attempts}/{attempt}/result"))).GetProperty("attemptId").GetGuid());
        } else if (mode == "free") {
            f.As("ExamManager");
            var detail = await Json(await f.Client.GetAsync($"{admin}/assessments/{id}"));
            var liveCopy = Guid.NewGuid();
            await Json(await f.Client.PutAsJsonAsync($"{drafts}/questions/{bank.Id}", new { scope = "copy", copyId = liveCopy,
                text = "Published exam replacement", options = new[] { "A", "B", "D" }, correctAnswer = 1,
                explanation = "Local to this version", examId = id, revision = detail.GetProperty("version").GetProperty("revision").GetInt32() }));
            f.As("STUDENT");
            var fresh = await Json(await f.Client.PostAsJsonAsync(attempts, request with { requestId = Guid.NewGuid() }));
            var freshContent = await Json(await f.Client.GetAsync($"{attempts}/{fresh.GetProperty("attemptId").GetGuid()}/active-section"));
            Assert.Equal(liveCopy, freshContent.GetProperty("questions")[0].GetProperty("questionId").GetGuid());
        } else {
            Assert.NotEqual(attempt, (await Json(await f.Client.PostAsJsonAsync(attempts, request with { requestId = Guid.NewGuid() }))).GetProperty("attemptId").GetGuid());
        }

        f.As("ExamManager");
        (await f.Client.PostAsJsonAsync($"{drafts}/{id}/archive", new { })).EnsureSuccessStatusCode();
        if (paid) await f.WithDb(async db => {
            var product = await db.Products.SingleAsync(p => p.Kind == "EXAM_ATTEMPT");
            Assert.False(product.Active);
        });
        var restored = await Json(await f.Client.PostAsJsonAsync($"{drafts}/{id}/unarchive", new { }));
        Assert.Equal(id, restored.GetProperty("id").GetString());
        Assert.Equal("PUBLISHED", restored.GetProperty("status").GetString());
        Assert.True(restored.GetProperty("availableForNewStarts").GetBoolean());
        (await f.Client.PostAsJsonAsync($"{drafts}/{id}/unarchive", new { })).EnsureSuccessStatusCode();
        if (paid) await f.WithDb(async db => {
            var product = await db.Products.SingleAsync(p => p.Kind == "EXAM_ATTEMPT");
            Assert.True(product.Active);
            Assert.Equal(150_000, product.PriceRial);
            Assert.Equal(2, await db.Orders.CountAsync(o => o.ProductId == product.Id));
        });
        f.As("STUDENT");
        var restoredConfiguration = await Json(await f.Client.GetAsync($"{publicExams}/{id}/configuration"));
        Assert.True(restoredConfiguration.GetProperty("availableForNewStarts").GetBoolean());
        Assert.Equal(1, restoredConfiguration.GetProperty("totalQuestions").GetInt32());
        Assert.Equal(720, restoredConfiguration.GetProperty("totalDurationSeconds").GetInt32());
        var result = await Json(await f.Client.GetAsync($"{attempts}/{attempt}/result"));
        Assert.Equal(attempt, result.GetProperty("attemptId").GetGuid());
        Assert.True(result.GetProperty("canReview").GetBoolean());
        var review = await f.Client.GetAsync($"{attempts}/{attempt}/review");
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        Assert.Equal(bank.Id, Assert.Single((await Json(review)).GetProperty("questions").EnumerateArray())
            .GetProperty("questionId").GetGuid());
    }
}
