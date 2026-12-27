using Jornal.Workflow.Core;
using Jornal.Workflow.Infrastructure;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed partial class WorkflowNativeMdbTests
{
    [Fact]
    public async Task RealWindowsHostCreatesValidDatabaseAndRunsOrderProjectCalculationTrashCycle()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Skip("Native Jet/ADOX MDB lifecycle requires Windows and the x86 AccessHost."); return; }
        var executable = NativeExecutable();
        using (var probe = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(executable, "--probe")
        { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true })!)
        {
            var error = probe.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            var output = probe.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await probe.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(probe.ExitCode == 0, "Native host startup: " + await error + await output);
        }
        var directory = Path.Combine(Path.GetTempPath(), "JournalNext-native-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "JournalNext.mdb"); var client = new WorkflowAccessClient(executable);
            var created = await client.SendAsync(new(1, WorkflowAccessOperation.Create, path), TestContext.Current.CancellationToken);
            Assert.True(new FileInfo(path).Length > 0); Assert.NotEqual(Guid.Empty, created.DatabaseId);
            Assert.Empty(created.Orders!); Assert.Empty(created.Catalog!.Employees); Assert.Empty(created.Catalog.Rates);
            var bytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<WorkflowValidationException>(() => client.SendAsync(new(1, WorkflowAccessOperation.Create, path), TestContext.Current.CancellationToken));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            var store = new WorkflowMdbStore(path, client, created.DatabaseId); await store.InspectAsync(TestContext.Current.CancellationToken);
            var book = await store.SaveEmployeeProfileAsync(null, "Технолог native test", 0xFF628DB2, TestContext.Current.CancellationToken); var actor = book.Employees.Single().Id;
            // A complete legacy import writes decimal thicknesses into both rates
            // and import keys; an integer-thickness tariff alone misses that path.
            var incoming = LegacyImportFixture();
            var importedAt = new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);
            var sourcePath = Path.Combine(directory, "Исходные цены.mdb");
            book = await store.WriteAsync(book.Version, w => LegacyPriceImport.Apply(w, sourcePath, incoming, importedAt), TestContext.Current.CancellationToken);
            Assert.Equal(152, book.Rates.Length); Assert.Equal(152, book.PriceSource!.ImportedKeys.Length);
            Assert.Equal(sourcePath, book.PriceSource.Path); Assert.Equal(importedAt, book.PriceSource.LoadedAt);
            Assert.Equal(0xFF628DB2, book.Employees.Single().ColorArgb); Assert.Equal(actor, book.Employees.Single().Id);
            foreach (var expected in incoming.Rates)
            {
                var actual = Assert.Single(book.Rates, r => LegacyPriceImport.Key(r) == expected.Key);
                Assert.Equal(expected.PricePerMeter, actual.PricePerMeter); Assert.Equal(1m, actual.PricePerPierce);
            }
            var importedIds = book.Rates.Select(r => r.Id).Order().ToArray();
            book = await store.WriteAsync(book.Version, w => LegacyPriceImport.Apply(w, sourcePath, incoming, importedAt.AddSeconds(1)), TestContext.Current.CancellationToken);
            Assert.Equal(importedIds, book.Rates.Select(r => r.Id).Order());
            Assert.Equal(152, book.PriceSource!.ImportedKeys.Length);
            // Exercise UPDATE as well as INSERT without converting exact decimals to Double.
            var precise = book.Rates.First();
            foreach (var value in new[] { 0.0000000001m, 123456789012345678.1234567890m, 13.1234567891m })
            {
                precise = precise with { PricePerMeter = value, PricePerPierce = value };
                book = await store.WriteAsync(book.Version, w => WorkflowChanges.SetRate(w, precise), TestContext.Current.CancellationToken);
                var saved = Assert.Single(book.Rates, r => r.Id == precise.Id);
                Assert.Equal(value, saved.PricePerMeter); Assert.Equal(value, saved.PricePerPierce);
            }
            var result = await store.CreateOrderFromNamesAsync("Менеджер native", "Заказчик native", actor, DateTimeOffset.Now, TestContext.Current.CancellationToken);
            var order = Assert.Single(result.Workspace.Orders);
            var machine = result.Workspace.Machines.First(); var at = new DateTimeOffset(2026, 10, 25, 1, 40, 10, TimeSpan.FromHours(3));
            var name = WorkflowProjectNames.Name(machine, 6, at); var folder = Path.Combine(directory, name);
            Directory.CreateDirectory(folder); var native = Path.Combine(folder, name + WorkflowProjectNames.Extension(machine));
            await File.WriteAllBytesAsync(native, [], TestContext.Current.CancellationToken);
            var project = new CuttingProject(Guid.NewGuid(), Guid.NewGuid(), 1, machine.Id, 6,
                name, native, machine.ImportProfile, at) { HasPlannedBending = true, HasPlannedChamfer = true };
            await WorkflowBendingFiles.EnsureAsync(project, TestContext.Current.CancellationToken);
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowProjects.Add(w, order.Id, order.Version, project, actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            Assert.True(order.Projects.Single().HasPlannedBending);
            const decimal calculatedThickness = 2.5m;
            book = await new WorkflowProjectMaintenance(store).RenameAsync(order.Id, order.Version, project.Id, machine.Id, calculatedThickness,
                actor, TestContext.Current.CancellationToken);
            order = book.Orders.Single(); var renamed = order.Projects.Single();
            Assert.Equal(WorkflowProjectNames.Name(machine, calculatedThickness, at), renamed.Name);
            Assert.Null(renamed.Rename); Assert.True(File.Exists(renamed.NativePath)); Assert.False(Directory.Exists(folder));
            Assert.True(renamed.HasPlannedBending);
            Assert.True(renamed.HasPlannedChamfer);
            Assert.True(Directory.Exists(Path.Combine(Path.GetDirectoryName(renamed.NativePath!)!, WorkflowBendingFiles.FolderName)));
            var legacyComment = "Первая строка.\r\n" + new string('Я', 230);
            var parameters = new CuttingParameters(machine.Name, "Ст3", "Базовая", calculatedThickness, "1500×3000", 1, 12.3456789m, 3, null, null, 1.2m, true, legacyComment)
            { MachineId = machine.Id, HasChamfer = true };
            var rate = new CuttingRate(Guid.NewGuid(), machine.Name, "Базовая", calculatedThickness, 111.25m, 1.5m) { MachineId = machine.Id };
            book = await store.WriteAsync(book.Version, w => WorkflowChanges.SetRate(w, rate), TestContext.Current.CancellationToken);
            var legacyToken = TestContext.Current.CancellationToken;
            var currentBeforeCalculation = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOrders, path, created.DatabaseId,
                OrderIds: [order.Id], OfficeSchema6: true, SupportsProjectInclusion: true), legacyToken);
            var legacyHeader = order with { Version = order.Version + 1, Blcb = "010001", Projects = [renamed with { HasPlannedBending = false, HasPlannedChamfer = false }] };
            var headerResult = await client.SendAsync(new(1, WorkflowAccessOperation.Apply, path, created.DatabaseId,
                Patch: new(null, currentBeforeCalculation.CatalogVersion, null, [new(order.Id, order.Version, legacyHeader)]),
                OfficeSchema6: true, SupportsProjectInclusion: true), legacyToken);
            order = Assert.Single(headerResult.Orders!);
            Assert.Equal("010001", order.Blcb);
            Assert.True(Assert.Single(order.Projects).HasPlannedBending);
            Assert.True(Assert.Single(order.Projects).HasPlannedChamfer);
            var legacyCalculation = WorkflowChanges.SaveSpecification(book with { Orders = [order] }, order.Id, order.Version, project.Id,
                parameters with { HasBending = false }, "native-1", new(2026, 10, 25), actor, at, null, machine.ImportProfile, rate).Orders.Single();
            var blockedCalculation = new WorkflowAccessRequest(1, WorkflowAccessOperation.Apply, path, created.DatabaseId,
                Patch: new(null, headerResult.CatalogVersion, null, [new(order.Id, order.Version, legacyCalculation)]), OfficeSchema6: true, SupportsProjectInclusion: true);
            var clientUpdate = await Assert.ThrowsAsync<WorkflowValidationException>(() => client.SendAsync(blockedCalculation, legacyToken));
            Assert.Contains("обновите программу", clientUpdate.Message);
            Assert.Equal(headerResult.Revision, (await client.SendAsync(new(1, WorkflowAccessOperation.ReadRevision, path, created.DatabaseId), legacyToken)).Revision);
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.SaveSpecification(w, order.Id, order.Version,
                project.Id, parameters, "native-1", new(2026, 10, 25), actor, at, null, machine.ImportProfile, rate), TestContext.Current.CancellationToken);
            order = book.Orders.Single(); Assert.Equal(CuttingCalculation.Calculate(parameters, rate), order.Specifications.Single().Current.Calculation);
            Assert.True(order.Specifications.Single().Current.Parameters.HasChamfer);
            Assert.False(order.Projects.Single().HasPlannedBending);
            Assert.False(order.Projects.Single().HasPlannedChamfer);
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.UpdateOrder(w, order.Id, order.Version,
                order.ManagerId, order.TechnologistId, "009337", actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            await MakeEarlierSchemaFixture(path);
            var versionOneBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await VerifyOfficeReadAsync(1, order, versionOneBytes);
            store = new WorkflowMdbStore(path, client, created.DatabaseId);
            using (var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                await Assert.ThrowsAsync<WorkflowValidationException>(() => store.InspectAsync(TestContext.Current.CancellationToken));
                Assert.Empty(Directory.GetFiles(directory, "*.schema-v1-*.bak"));
                Assert.Empty(Directory.GetFiles(directory, ".Workflow-upgrade-*.mdb"));
            }
            Assert.Equal(versionOneBytes, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            await store.InspectAsync(TestContext.Current.CancellationToken);
            var backup = Assert.Single(Directory.GetFiles(directory, "*.schema-v1-*.bak"));
            Assert.Equal(versionOneBytes, await File.ReadAllBytesAsync(backup, TestContext.Current.CancellationToken));
            var upgraded = await store.ReadOrderAsync(order.Id, TestContext.Current.CancellationToken);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(order), System.Text.Json.JsonSerializer.Serialize(upgraded.Orders.Single()));
            await store.InspectAsync(TestContext.Current.CancellationToken); Assert.Single(Directory.GetFiles(directory, "*.schema-v1-*.bak"));
            var marked = await store.RecordShopHandoffAsync(order.Id, order.Version, actor, at, TestContext.Current.CancellationToken);
            Assert.True(marked.Orders.Single().HasCurrentShopHandoff); Assert.Equal(order.Version, marked.Orders.Single().Version);
            Assert.Equal(marked.Version, await store.ReadBackgroundRevisionAsync(TestContext.Current.CancellationToken));
            var background = await store.PrepareBackgroundReadAsync(TestContext.Current.CancellationToken);
            Assert.True(store.TryAcceptBackgroundRead(background));
            Assert.True(background.Workspace.Orders.Single().HasCurrentShopHandoff);
            Assert.Single(Directory.GetFiles(directory, "*.schema-v1-*.bak"));
            await MakeEarlierSchemaFixture(path, 2);
            var versionTwoBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await store.InspectAsync(TestContext.Current.CancellationToken);
            Assert.Equal(versionTwoBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v2-*.bak")), TestContext.Current.CancellationToken));
            var v2 = (await store.ReadOrderAsync(order.Id, TestContext.Current.CancellationToken)).Orders.Single();
            Assert.NotNull(v2.ShopHandoff); Assert.Null(v2.ShopHandoff.ContentHash); Assert.True(v2.HasCurrentShopHandoff);
            Assert.All(v2.Projects, p => Assert.Null(p.ShopHandoff));
            await MakeEarlierSchemaFixture(path, 3);
            var versionThreeBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await store.InspectAsync(TestContext.Current.CancellationToken);
            Assert.Equal(versionThreeBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v3-*.bak")), TestContext.Current.CancellationToken));
            var v3 = (await store.ReadOrderAsync(order.Id, TestContext.Current.CancellationToken)).Orders.Single();
            Assert.Equal(v2.ShopHandoff, v3.ShopHandoff); Assert.All(v3.Projects, p => Assert.Null(p.ShopHandoff));
            var refreshed = (await store.RecordShopHandoffAsync(v3.Id, v3.Version, actor, at, TestContext.Current.CancellationToken)).Orders.Single();
            Assert.All(refreshed.Projects, p => Assert.NotNull(p.ShopHandoff!.ProjectInputs));
            await MakeEarlierSchemaFixture(path, 4);
            var versionFourBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await store.InspectAsync(TestContext.Current.CancellationToken);
            Assert.Equal(versionFourBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v4-*.bak")), TestContext.Current.CancellationToken));
            var v4 = (await store.ReadOrderAsync(order.Id, TestContext.Current.CancellationToken)).Orders.Single();
            Assert.Equal(refreshed.ShopHandoff, v4.ShopHandoff);
            Assert.All(v4.Projects, p => { Assert.NotNull(p.ShopHandoff); Assert.Null(p.ShopHandoff.ProjectInputs); });
            refreshed = (await store.RecordShopHandoffAsync(v4.Id, v4.Version, actor, at, TestContext.Current.CancellationToken)).Orders.Single();
            Assert.All(refreshed.Projects, p => Assert.NotNull(p.ShopHandoff!.ProjectInputs));
            Assert.All(refreshed.Projects.Where(p => refreshed.Items.Any(i => i.IsIncluded && i.CurrentProjectId == p.Id)), p => Assert.Equal(WorkflowShopHandoff.ProjectHash(refreshed, p.Id), p.ShopHandoff!.ContentHash));
            Assert.Equal(WorkflowShopHandoff.Hash(refreshed), refreshed.ShopHandoff!.ContentHash);
            await MakeEarlierSchemaFixture(path, 5);
            var versionFiveBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await store.InspectAsync(TestContext.Current.CancellationToken);
            Assert.Equal(versionFiveBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v5-*.bak")), TestContext.Current.CancellationToken));
            var v5 = await store.ReadOrderAsync(refreshed.Id, TestContext.Current.CancellationToken);
            Assert.All(v5.Machines, m => Assert.Null(m.ShopFolderName));
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(refreshed), System.Text.Json.JsonSerializer.Serialize(v5.Orders.Single()));
            await store.WriteAsync(v5.Version, w => WorkflowChanges.UpdateCatalog(w,
                w.Machines.Select(m => m.Id == machine.Id ? m with { ShopFolderName = "Unimach&HL" } : m).ToArray(), w.Rates),
                TestContext.Current.CancellationToken);
            book = await new WorkflowMdbStore(path, client, created.DatabaseId).ReadAsync(TestContext.Current.CancellationToken);
            Assert.Equal("Unimach&HL", book.Machines.Single(m => m.Id == machine.Id).ShopFolderName);
            await MakeEarlierSchemaFixture(path, 6);
            var versionSixBytes = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
            await VerifyOfficeReadAsync(6, book.Orders.Single(), versionSixBytes);
            var remoteCopy = Path.Combine(directory, "remote-schema-6.mdb");
            File.Copy(path, remoteCopy);
            var remoteToken = TestContext.Current.CancellationToken;
            var earlier = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOrders, remoteCopy, created.DatabaseId,
                OrderIds: [refreshed.Id], OfficeSchema6: true, SupportsProjectInclusion: true), remoteToken);
            var earlierOrder = Assert.Single(earlier.Orders!);
            var updated = earlierOrder with
            {
                Version = earlierOrder.Version + 1, Blcb = "1234",
                Specifications = earlierOrder.Specifications.Select(specification => specification with
                { Current = specification.Current with { Parameters = specification.Current.Parameters with { Comment = "Правка из дома" } } }).ToArray()
            };
            var applied = await client.SendAsync(new(1, WorkflowAccessOperation.Apply, remoteCopy, created.DatabaseId,
                Patch: new(null, earlier.CatalogVersion, null, [new(earlierOrder.Id, earlierOrder.Version, updated)]),
                OfficeSchema6: true, SupportsProjectInclusion: true), remoteToken);
            Assert.Equal("1234", Assert.Single(applied.Orders!).Blcb);
            Assert.Equal("Правка из дома", Assert.Single(Assert.Single(applied.Orders!).Specifications).Current.Parameters.Comment);
            Assert.Equal(6, (await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeRevision, remoteCopy), remoteToken)).OfficeSchemaVersion);
            Assert.Empty(Directory.GetFiles(directory, "remote-schema-6.mdb.schema-*"));
            await store.InspectAsync(TestContext.Current.CancellationToken);
            var versionSixBackup = Assert.Single(Directory.GetFiles(directory, "*.schema-v6-*.bak"));
            Assert.Equal(versionSixBytes, await File.ReadAllBytesAsync(versionSixBackup, TestContext.Current.CancellationToken));
            var v6 = await store.ReadOrderAsync(refreshed.Id, TestContext.Current.CancellationToken);
            Assert.Equal(legacyComment, v6.Orders.Single().Specifications.Single().Current.Parameters.Comment);
            Assert.Equal("Unimach&HL", v6.Machines.Single(m => m.Id == machine.Id).ShopFolderName);
            await store.InspectAsync(TestContext.Current.CancellationToken);
            Assert.Single(Directory.GetFiles(directory, "*.schema-v6-*.bak"));
            await MakeEarlierSchemaFixture(path, 7);
            var versionSevenBytes = await File.ReadAllBytesAsync(path, remoteToken);
            await VerifyOfficeReadAsync(7, v6.Orders.Single(), versionSevenBytes);
            var v7 = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOrders, path, created.DatabaseId,
                OrderIds: [refreshed.Id], OfficeSchema6: true, SupportsProjectInclusion: true), remoteToken);
            Assert.Equal(7, v7.OfficeSchemaVersion);
            Assert.False(Assert.Single(Assert.Single(v7.Orders!).Projects).HasPlannedBending);
            await store.InspectAsync(remoteToken);
            Assert.Equal(versionSevenBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v7-*.bak")), remoteToken));
            // A prepared calculation patch may cross a metadata-only transfer commit.
            var latest = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOrders, path, created.DatabaseId, OrderIds: [refreshed.Id]), TestContext.Current.CancellationToken);
            var raced = await client.SendAsync(new(1, WorkflowAccessOperation.Apply, path, created.DatabaseId,
                Patch: new(null, latest.CatalogVersion, null, [new(refreshed.Id, refreshed.Version, v3 with { Version = v3.Version + 1, Blcb = "009338" })])), TestContext.Current.CancellationToken);
            var savedAfterTransfer = raced.Orders!.Single();
            Assert.Equal(refreshed.ShopHandoff, savedAfterTransfer.ShopHandoff);
            Assert.Equal(refreshed.Projects.Single().ShopHandoff, savedAfterTransfer.Projects.Single().ShopHandoff);
            refreshed = savedAfterTransfer;
            var unmarked = (await store.ClearShopHandoffAsync(refreshed.Id, refreshed.Version, WorkflowHandoffClearExpected.From(refreshed), actor, TestContext.Current.CancellationToken)).Orders.Single();
            Assert.Null(unmarked.ShopHandoff); Assert.Equal(refreshed.Version, unmarked.Version);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(refreshed.Specifications), System.Text.Json.JsonSerializer.Serialize(unmarked.Specifications));
            var afterClear = await client.SendAsync(new(1, WorkflowAccessOperation.Apply, path, created.DatabaseId,
                Patch: new(null, raced.CatalogVersion, null, [new(unmarked.Id, unmarked.Version, refreshed with { Version = unmarked.Version + 1 })])), TestContext.Current.CancellationToken);
            unmarked = afterClear.Orders!.Single(); Assert.Null(unmarked.ShopHandoff); Assert.All(unmarked.Projects, p => Assert.Null(p.ShopHandoff));
            await store.RecordShopHandoffAsync(unmarked.Id, unmarked.Version, actor, at.AddMinutes(1), TestContext.Current.CancellationToken);
            book = await new WorkflowMdbStore(path, client, created.DatabaseId).ReadAsync(TestContext.Current.CancellationToken);
            Assert.True(book.Orders.Single().HasCurrentShopHandoff); order = book.Orders.Single();
            var secondName = WorkflowProjectNames.Name(machine, calculatedThickness, at.AddSeconds(1)); var secondFolder = Path.Combine(directory, secondName);
            Directory.CreateDirectory(secondFolder); var secondNative = Path.Combine(secondFolder, secondName + WorkflowProjectNames.Extension(machine));
            await File.WriteAllBytesAsync(secondNative, [], TestContext.Current.CancellationToken);
            var second = renamed with { Id = Guid.NewGuid(), Variant = 2, Name = secondName, NativePath = secondNative, CreatedAt = at.AddSeconds(1) };
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowProjects.Add(w, order.Id, order.Version, second, actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.SaveSpecification(w, order.Id, order.Version,
                second.Id, parameters, "native-2", new(2026, 10, 25), actor, at, null, machine.ImportProfile, rate), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            await MakeEarlierSchemaFixture(path, WorkflowMdbSchema.PlannedBendingVersion);
            var versionEightBytes = await File.ReadAllBytesAsync(path, remoteToken);
            var v8 = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOrders, path, created.DatabaseId,
                OrderIds: [order.Id], OfficeSchema6: true, SupportsProjectInclusion: true), remoteToken);
            Assert.Equal(WorkflowMdbSchema.PlannedBendingVersion, v8.OfficeSchemaVersion);
            Assert.Equal(renamed.Id, Assert.Single(Assert.Single(v8.Orders!).IncludedProjects).Id);
            await store.InspectAsync(remoteToken);
            Assert.Equal(versionEightBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v8-*.bak")), remoteToken));
            order = Assert.Single((await store.ReadOrderAsync(order.Id, remoteToken)).Orders);
            Assert.Equal(renamed.Id, Assert.Single(order.IncludedProjects).Id);
            await MakeEarlierSchemaFixture(path, WorkflowMdbSchema.ProjectInclusionVersion);
            var versionNineBytes = await File.ReadAllBytesAsync(path, remoteToken);
            await VerifyOfficeReadAsync(WorkflowMdbSchema.ProjectInclusionVersion, order, versionNineBytes);
            await store.InspectAsync(remoteToken);
            Assert.Equal(versionNineBytes, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(directory, "*.schema-v9-*.bak")), remoteToken));
            var incompatible = new WorkflowAccessRequest(1, WorkflowAccessOperation.ReadOrders, path, created.DatabaseId,
                OrderIds: [order.Id], OfficeSchema6: true);
            var update = await Assert.ThrowsAsync<WorkflowValidationException>(() => client.SendAsync(incompatible, remoteToken));
            Assert.Contains("Обновите", update.Message);

            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowProjects.SetIncluded(w, order.Id, order.Version, renamed.Id, false, actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowProjects.SetIncluded(w, order.Id, order.Version, second.Id, true, actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single(); Assert.Equal(second.Id, Assert.Single(order.IncludedProjects).Id);
            Assert.Equal(second.Id, Assert.Single(order.ActiveSpecifications).Id);
            store.Query = new(Search: "заКАЗЧИК СТ3"); book = await store.ReadAsync(TestContext.Current.CancellationToken); Assert.Single(book.Orders);
            // Exercise actual Jet EXISTS/correlations, not the managed MemoryMdb filter.
            async Task CheckFilter(WorkflowOrderFilter filter, int expected, string search = "")
            {
                var response = await client.SendAsync(new(1, WorkflowAccessOperation.Read, path, created.DatabaseId,
                    Query: new(Search: search, Limit: 1, Filter: filter)), TestContext.Current.CancellationToken);
                Assert.Equal(expected, response.TotalCount); Assert.Equal(expected, response.PageIds!.Length);
            }
            await CheckFilter(new(actor, WorkflowWorkFilter.InWork, true, true), 1);
            await CheckFilter(new(), 1, "2,5 мм");
            await CheckFilter(new(), 1, "2.5 мм");
            await CheckFilter(new(Guid.NewGuid()), 0);
            await CheckFilter(new(Work: WorkflowWorkFilter.NotSent), 0);
            var outsideDay = order.CreatedAt.AddDays(1);
            var outside = await client.SendAsync(new(1, WorkflowAccessOperation.Read, path, created.DatabaseId,
                Query: new(outsideDay, outsideDay.AddDays(1), order.ReferenceNumber, Filter: new(WithBending: true))), TestContext.Current.CancellationToken);
            Assert.Equal(0, outside.TotalCount); Assert.Empty(outside.PageIds!);
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowProjects.SetIncluded(w, order.Id, order.Version,
                second.Id, false, actor, at), TestContext.Current.CancellationToken); order = book.Orders.Single();
            await CheckFilter(new(WithBending: true), 0); await CheckFilter(new(WithChamfer: true), 0);
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowProjects.SetIncluded(w, order.Id, order.Version,
                second.Id, true, actor, at), TestContext.Current.CancellationToken); order = book.Orders.Single();
            var longComment = legacyComment + "\r\n" + new string('Ж', 2_000) + "\r\nОтдельнаяПроверкаХвоста";
            var original = Assert.Single(order.ActiveSpecifications).Current;
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.SaveSpecificationComment(w, order.Id, order.Version,
                second.Id, longComment, actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            var reread = await store.ReadOrderAsync(order.Id, TestContext.Current.CancellationToken);
            var commented = Assert.Single(reread.Orders.Single().ActiveSpecifications).Current;
            Assert.Equal(original.Parameters with { Comment = longComment }, commented.Parameters);
            Assert.Equal(original.Calculation, commented.Calculation);
            await CheckFilter(new(), 1, "отдельнаяпроверкахвоста");
            await CheckFilter(new(WithBending: true, WithChamfer: true), 1);
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.SaveSpecification(w, order.Id, order.Version,
                second.Id, commented.Parameters with { HasBending = false, HasChamfer = false }, "native-2", new(2026, 10, 25), actor, at, null,
                machine.ImportProfile, rate), TestContext.Current.CancellationToken);
            order = book.Orders.Single();
            await CheckFilter(new(WithBending: true), 0); await CheckFilter(new(WithChamfer: true), 0); // The old variant still has both operations.
            await CheckFilter(new(Work: WorkflowWorkFilter.InWork), 1); // Changed handoff remains in work.
            book = await store.WriteOrderAsync(order.Id, order.Version, w => WorkflowChanges.MoveOrderToTrash(w, order.Id, order.Version, actor, at), TestContext.Current.CancellationToken);
            order = book.Orders.Single(); Assert.True(order.IsDeleted);
            var officeAfterTrash = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeOrders, path), TestContext.Current.CancellationToken);
            Assert.Equal(WorkflowMdbSchema.Version, officeAfterTrash.OfficeSchemaVersion);
            Assert.Equal(0, officeAfterTrash.TotalCount);
            Assert.Empty(officeAfterTrash.OfficeOrders!);
            var officeProjectsAfterTrash = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeProjects, path,
                OrderIds: [order.Id]), TestContext.Current.CancellationToken);
            Assert.Empty(officeProjectsAfterTrash.OfficeProjects!);
            book = await store.ReadTrashAsync(TestContext.Current.CancellationToken); Assert.Single(book.Orders, o => o.IsDeleted);
            await store.PurgeTrashedOrdersAsync([new(order.Id, order.Version)], actor, TestContext.Current.CancellationToken);
            Assert.Empty((await store.ReadAsync(TestContext.Current.CancellationToken)).Orders);
            Assert.Empty(Directory.EnumerateFiles(directory, ".JournalNext-create-*"));
            await Assert.ThrowsAsync<WorkflowValidationException>(() => new WorkflowMdbStore(path, client, Guid.NewGuid()).InspectAsync(TestContext.Current.CancellationToken));
            var draftId = Guid.NewGuid();
            var importedOrder = await ImportDraftAsync();
            var afterImport = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeOrders, path), TestContext.Current.CancellationToken);
            Assert.Equal(draftId, importedOrder.Id);
            Assert.Equal(actor, importedOrder.CreatedById);
            Assert.Equal(importedOrder.ReferenceNumber, (await ImportDraftAsync()).ReferenceNumber);
            var afterReplay = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeOrders, path), TestContext.Current.CancellationToken);
            Assert.Equal(afterImport.Revision, afterReplay.Revision);
            Assert.Equal(draftId, Assert.Single(afterReplay.OfficeOrders!).Id);

            Task<WorkflowOrder> ImportDraftAsync() => new WorkflowMdbStore(path, client, created.DatabaseId)
                .ImportEmptyOrderAsync(draftId, "Менеджер native", "Тестовая заявка с Linux", "Технолог native test",
                    at, TestContext.Current.CancellationToken);

            async Task VerifyOfficeReadAsync(int schema, WorkflowOrder activeOrder, byte[] databaseBytes)
            {
                var token = TestContext.Current.CancellationToken;
                var status = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeRevision, path), token);
                var page = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeOrders, path), token);
                Assert.Equal(schema, status.OfficeSchemaVersion);
                Assert.Equal(schema, page.OfficeSchemaVersion);
                Assert.Equal(status.Revision, page.Revision);
                Assert.Equal(1, page.TotalCount);
                Assert.Equal(new WorkflowOfficeOrder(activeOrder.Id, activeOrder.ReferenceNumber, "Заказчик native", activeOrder.Version, activeOrder.UpdatedAt),
                    Assert.Single(page.OfficeOrders!));
                var projects = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeProjects, path,
                    OrderIds: [activeOrder.Id]), token);
                Assert.Equal(schema, projects.OfficeSchemaVersion);
                Assert.Equal(status.Revision, projects.Revision);
                Assert.Equal(activeOrder.Projects.Where(project => project.NativePath is not null && project.DeletedAt is null)
                        .OrderBy(project => project.Id)
                        .Select(project => new WorkflowOfficeProject(project.Id, project.Name, project.NativePath!)),
                    projects.OfficeProjects!.OrderBy(project => project.Id));
                var technologists = await client.SendAsync(new(1, WorkflowAccessOperation.ReadOfficeTechnologists, path), token);
                Assert.Equal(schema, technologists.OfficeSchemaVersion);
                Assert.Empty(technologists.Orders!);
                Assert.False(technologists.OfficeSchemaIsCurrent);
                Assert.Contains(technologists.OfficeTechnologists!, person => person.Id == activeOrder.TechnologistId);
                Assert.DoesNotContain(technologists.OfficeTechnologists!, person => person.Id == activeOrder.ManagerId);
                Assert.Equal(databaseBytes, await File.ReadAllBytesAsync(path, token));
                Assert.Empty(Directory.GetFiles(directory, $"*.schema-v{schema}-*.bak"));
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    private static async Task MakeEarlierSchemaFixture(string path, int schema = 1)
    {
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SysWOW64", "WindowsPowerShell", "v1.0", "powershell.exe");
        var start = new System.Diagnostics.ProcessStartInfo(powershell) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        start.Environment["WORKFLOW_SCHEMA_FIXTURE"] = path;
        start.ArgumentList.Add("-NoProfile"); start.ArgumentList.Add("-NonInteractive"); start.ArgumentList.Add("-Command");
        var sql = new List<string>();
        if (schema < WorkflowMdbSchema.PlannedChamferVersion) sql.Add("ALTER TABLE [cutting_projects] DROP COLUMN [planned_chamfer]");
        if (schema < WorkflowMdbSchema.ProjectInclusionVersion) sql.Add("ALTER TABLE [cutting_projects] DROP COLUMN [project_inclusion]");
        if (schema < WorkflowMdbSchema.PlannedBendingVersion) sql.Add("ALTER TABLE [cutting_projects] DROP COLUMN [planned_bending]");
        if (schema < 7) sql.Add("ALTER TABLE [specifications] ALTER COLUMN [comment] TEXT(255)");
        if (schema < 6) sql.Add("ALTER TABLE [machines] DROP COLUMN [shop_folder_name]");
        if (schema < 5) sql.Add("DROP TABLE [project_shop_handoff_inputs]");
        if (schema < 4) sql.Add("DROP TABLE [project_shop_handoffs]");
        if (schema == 1) sql.Add("DROP TABLE [order_shop_handoffs]");
        if (schema == 2) sql.Add("ALTER TABLE [order_shop_handoffs] DROP COLUMN [content_hash]");
        sql.Add($"UPDATE [app_metadata] SET [schema_version]={schema} WHERE [singleton]=1");
        start.ArgumentList.Add("$ErrorActionPreference='Stop'; $c=New-Object -ComObject ADODB.Connection; try { $c.Open('Provider=Microsoft.Jet.OLEDB.4.0;Data Source=' + $env:WORKFLOW_SCHEMA_FIXTURE); " +
            string.Join(" ", sql.Select(statement => "$null=$c.Execute('" + statement + "');")) +
            " } finally { if ($c.State -ne 0) {$c.Close()}; [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($c) }");
        using var process = System.Diagnostics.Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        var output = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, "Create isolated earlier-schema MDB fixture: " + await error + await output);
    }

    private static LegacyPriceCatalog LegacyImportFixture()
    {
        // Synthetic prices only; no business data from the reported MDB.
        decimal[] thicknesses = [0.5m, 0.8m, 1, 1.2m, 1.5m, 2, 2.5m, 3, 4, 5, 6, 8, 10, 12, 14, 15, 16, 18, 20, 22, 25, 28, 30, 32, 36, 40, 50, 55, 60];
        (string Machine, string Group, int Count)[] bindings =
        [
            ("Лазер", "Базовая", 29), ("Плазма", "Базовая", 17), ("Газо-кислородная", "Базовая", 19),
            ("HansLaser", "Базовая", 29), ("HansLaser", "Нержавеющая сталь", 29), ("HansLaser", "Цветные металлы", 29)
        ];
        return new(WorkflowMachine.Defaults().Where(m => m.LegacyKey is not null).ToArray(),
            bindings.SelectMany(b => thicknesses.Take(b.Count).Select((t, i) =>
                new LegacyMeterRate(new(b.Machine, b.Group, t), i == 0 ? 0 : 13.123456789m + i))).ToArray(), []);
    }
}
