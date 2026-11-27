using Microsoft.AspNetCore.DataProtection;
using PrQuality.Access;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Fixes;
using PrQuality.Projects;
using PrQuality.Review;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Usage;

// Standalone AI/verification worker: claims leased jobs (review.run, run.verify, map.index) from PostgreSQL.
// Deploy separately from the API (Cloud Run job/service); set Worker:Enabled=false on the API to split roles.
var builder = Host.CreateApplicationBuilder(args);
var c = builder.Configuration;
var dp = builder.Services.AddDataProtection().SetApplicationName("pr-quality");
if (c["DataProtection:KeysPath"] is { Length: > 0 } keys) dp.PersistKeysToFileSystem(new DirectoryInfo(keys));
builder.Services.AddShared(c).AddAi(c).AddUsage(c).AddAccess(c).AddProjects(c).AddExecution(c).AddReview(c).AddFixes(c);
builder.Services.AddHostedService<JobWorker>();
builder.Build().Run();
