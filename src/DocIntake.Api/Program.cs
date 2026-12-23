using System.Text.Json.Serialization;
using DocIntake.Api;
using DocIntake.Core.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Azure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();

builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));   // "Received", not 0

builder.Services.AddDbContext<DocIntakeDb>(o => o.UseSqlServer(builder.Configuration["Sql"]));

builder.Services.AddAzureClients(c =>
    c.AddBlobServiceClient(builder.Configuration["Storage:ConnectionString"]));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseDefaultFiles();   // "/" shows index.html
app.UseStaticFiles();    // serves wwwroot/

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// Phase 1: POST /documents, GET /documents/{id}   (see docs/PLAN.md)
app.MapDocuments();


app.Run();
