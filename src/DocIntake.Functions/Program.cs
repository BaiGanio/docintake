using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Hosting;

// Isolated worker model. Functions are added from Phase 2 (see docs/PLAN.md).
var builder = FunctionsApplication.CreateBuilder(args);

builder.Build().Run();
