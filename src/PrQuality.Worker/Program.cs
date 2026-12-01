using PrQuality.Access;
using PrQuality.Costs;
using PrQuality.AI;
using PrQuality.Execution;
using PrQuality.Fixes;
using PrQuality.Projects;
using PrQuality.Review;
using PrQuality.Shared;
using PrQuality.Shared.Jobs;
using PrQuality.Shared.Platform;
using PrQuality.Usage;

// Standalone AI/verification worker: claims leased jobs (review.run, run.verify, map.index) from PostgreSQL.
// Deploy separately from the API (Cloud Run job/service); set Worker:Enabled=false on the API to split roles.
var builder = Host.CreateApplicationBuilder(args);
var c = builder.Configuration;
builder.Services.AddPrqDataProtection(c);
builder.Services.AddShared(c).AddAi(c).AddUsage(c).AddCosts(c).AddAccess(c).AddProjects(c).AddExecution(c).AddReview(c).AddFixes(c);
builder.Services.AddHostedService<JobWorker>();
builder.Build().Run();
