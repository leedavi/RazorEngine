using System;
using System.IO;
using System.Reflection;
using System.Runtime.Remoting;
using NUnit.Framework;
using RazorEngine.Compilation;
using RazorEngine.Configuration;
using RazorEngine.Templating;

namespace Test.RazorEngine
{
    [Serializable]
    public class DnnPersistentCacheDomainResult
    {
        public string Output;
        public int CacheFileCount;
        public string GeneratedAssemblyName;
        public Guid TemplateMvid;
        public Guid ArtifactMvid;
    }

    public static class DnnPersistentCacheTestInspection
    {
        private const string CacheAssemblyPrefix = "CompiledRazorTemplates.Dynamic.Cache_";

        public static ICompiledTemplate GetTemplate(TemplateServiceConfiguration config, IRazorEngineService service, string keyName)
        {
            ICompiledTemplate template;
            Assert.IsTrue(config.CachingProvider.TryRetrieveTemplate(service.GetKey(keyName), null, out template),
                "The rendered template must be present in the service's caching provider.");
            Assert.IsNotNull(template);
            return template;
        }

        public static Guid ReadArtifactMvid(string siteRoot, ICompiledTemplate template)
        {
            var name = template.TemplateAssembly.GetName().Name;
            Assert.That(name, Does.StartWith(CacheAssemblyPrefix));
            var identity = name.Substring(CacheAssemblyPrefix.Length);
            var store = new PersistentAssemblyStore(Path.Combine(siteRoot, "App_Data", "RazorEngine"));
            var slot = PersistentCompilationIdentity.CreateSlot(template.Template.TemplateFile,
                template.Key.GetUniqueKeyString(), template.ModelType ?? typeof(System.Dynamic.DynamicObject), typeof(TemplateBase<>));
            var cachePath = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Cache");
            var filesBeforeRead = Directory.Exists(cachePath) ? string.Join(", ", Directory.GetFiles(cachePath)) : "<none>";
            var bytes = store.TryRead(slot, identity);
            Assert.IsNotNull(bytes, "Expected slot " + slot + "; cache before read: " + filesBeforeRead);
            return Assembly.Load(bytes).ManifestModule.ModuleVersionId;
        }

        public static int CacheFileCount(string siteRoot)
        {
            var root = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Cache");
            return Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length : 0;
        }
    }

    public class DnnPersistentCacheDomainHelper : global::RazorEngine.CrossAppDomainObject
    {
        public DnnPersistentCacheDomainResult Compile(string siteRoot, string source, string keyName, string additionalAssemblyPath)
        {
            AppDomain.CurrentDomain.SetData(".appPath", siteRoot);
            if (additionalAssemblyPath != null)
                Assembly.LoadFrom(additionalAssemblyPath);
            var config = new TemplateServiceConfiguration { Debug = false };
            using (var service = RazorEngineService.Create(config))
            {
                var output = service.RunCompile(source, keyName);
                var template = DnnPersistentCacheTestInspection.GetTemplate(config, service, keyName);
                return new DnnPersistentCacheDomainResult
                {
                    Output = output,
                    CacheFileCount = DnnPersistentCacheTestInspection.CacheFileCount(siteRoot),
                    GeneratedAssemblyName = template.TemplateAssembly.GetName().Name,
                    TemplateMvid = template.TemplateAssembly.ManifestModule.ModuleVersionId,
                    ArtifactMvid = DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, template)
                };
            }
        }

        public DnnPersistentCacheDomainResult CompileInAspNetHost(string siteRoot, string additionalAssemblyPath)
        {
            Assert.That(System.Web.Hosting.HostingEnvironment.IsHosted, Is.True);
            return Compile(siteRoot, "ASP.NET hosted template", "aspnet-hosted-template", additionalAssemblyPath);
        }

        public void UnloadAspNetHost()
        {
            System.Web.HttpRuntime.UnloadAppDomain();
        }

        public Guid CompileWithHostedReferences(string siteRoot, bool loadAdditional, bool configureAdditional, string additionalAssemblyPath)
        {
            var assemblies = new System.Collections.Generic.List<Assembly>
            {
                typeof(object).Assembly,
                typeof(System.Linq.Enumerable).Assembly,
                typeof(System.Dynamic.DynamicObject).Assembly,
                typeof(TemplateBase).Assembly,
                typeof(Microsoft.CSharp.RuntimeBinder.Binder).Assembly
            };
            if (loadAdditional || configureAdditional)
            {
                var additional = Assembly.LoadFrom(additionalAssemblyPath);
                if (configureAdditional)
                    assemblies.Add(additional);
            }
            var context = new TypeContext("RazorEngine_PersistentTemplate", new System.Collections.Generic.HashSet<string>())
            {
                PersistentTemplateKey = "hosted-reference-template",
                TemplateContent = new LoadedTemplateSource("hosted template"),
                TemplateType = typeof(TemplateBase<>),
                ModelType = typeof(System.Dynamic.DynamicObject)
            };
            using (var compiler = (global::RazorEngine.Roslyn.CSharp.RoslynCompilerServiceBase)
                new global::RazorEngine.Roslyn.RoslynCompilerServiceFactory().CreateCompilerService(global::RazorEngine.Language.CSharp))
            {
                compiler.PersistentCacheRoot = Path.Combine(siteRoot, "App_Data", "RazorEngine");
                compiler.ReferenceResolver = new global::RazorEngine.Compilation.ReferenceResolver.HostedReferenceResolver(() => assemblies);
                return compiler.CompileType(context).Item1.Assembly.ManifestModule.ModuleVersionId;
            }
        }

        public string CompileDebug(string siteRoot)
        {
            AppDomain.CurrentDomain.SetData(".appPath", siteRoot);
            var config = new TemplateServiceConfiguration { Debug = true };
            using (var service = RazorEngineService.Create(config))
            {
                Assert.AreEqual("Debug output", service.RunCompile("Debug output", "debug-template"));
                var template = DnnPersistentCacheTestInspection.GetTemplate(config, service, "debug-template");
                var path = template.CompilationData.TmpFolder;
                Assert.That(File.Exists(Path.Combine(path, "template.cs")), Is.True);
                Assert.That(File.Exists(Path.Combine(path, "template.dll")), Is.True);
                Assert.That(File.Exists(Path.Combine(path, "template.pdb")), Is.True);
                return path;
            }
        }

        public string CompileCodeDomDebug(string siteRoot)
        {
            AppDomain.CurrentDomain.SetData(".appPath", siteRoot);
            var config = new TemplateServiceConfiguration
            {
                Debug = true,
                CompilerServiceFactory = new DefaultCompilerServiceFactory()
            };
            using (var service = RazorEngineService.Create(config))
            {
                Assert.AreEqual("Debug output", service.RunCompile("Debug output", "codedom-debug"));
                var template = DnnPersistentCacheTestInspection.GetTemplate(config, service, "codedom-debug");
                var path = template.CompilationData.TmpFolder;
                Assert.That(File.Exists(Path.Combine(path, "generated_template.cs")), Is.True);
                Assert.That(Directory.GetFiles(path, "*.dll"), Has.Length.EqualTo(1));
                Assert.That(Directory.GetFiles(path, "*.pdb"), Has.Length.EqualTo(1));
                var scratch = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Temp");
                Assert.That(Directory.GetDirectories(scratch), Is.Empty);
                return path;
            }
        }
    }

    [TestFixture]
    [NonParallelizable]
    public class DnnPersistentCacheTests
    {
        private object oldAppPath;
        private string siteRoot;

        [SetUp]
        public void SetUp()
        {
            oldAppPath = AppDomain.CurrentDomain.GetData(".appPath");
            siteRoot = Path.Combine(Path.GetTempPath(), "RazorEngine.DnnPersistentCacheTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(siteRoot);
            AppDomain.CurrentDomain.SetData(".appPath", siteRoot);
        }

        [TearDown]
        public void TearDown()
        {
            AppDomain.CurrentDomain.SetData(".appPath", oldAppPath);
            if (Directory.Exists(siteRoot))
                Directory.Delete(siteRoot, true);
        }

        [Test]
        public void PersistentGeneratedSourceDoesNotDependOnNamespaceInsertionOrder()
        {
            var firstNamespaces = new System.Collections.Generic.HashSet<string> { "System.Text", "System.Collections", "System.IO" };
            var secondNamespaces = new System.Collections.Generic.HashSet<string> { "System.IO", "System.Collections", "System.Text" };
            var first = new TypeContext("RazorEngine_PersistentTemplate", firstNamespaces)
            {
                PersistentTemplateKey = "stable-key",
                TemplateContent = new LoadedTemplateSource("Hello"),
                TemplateType = typeof(TemplateBase<>),
                ModelType = typeof(System.Dynamic.DynamicObject)
            };
            var second = new TypeContext("RazorEngine_PersistentTemplate", secondNamespaces)
            {
                PersistentTemplateKey = "stable-key",
                TemplateContent = new LoadedTemplateSource("Hello"),
                TemplateType = typeof(TemplateBase<>),
                ModelType = typeof(System.Dynamic.DynamicObject)
            };
            using (var compiler = new global::RazorEngine.Roslyn.RoslynCompilerServiceFactory().CreateCompilerService(global::RazorEngine.Language.CSharp))
            {
                var service = (CompilerServiceBase)compiler;
                Assert.That(service.GetCodeCompileUnit(second), Is.EqualTo(service.GetCodeCompileUnit(first)));
            }
        }

        [Test]
        public void ReferenceLoadOrderDoesNotChangePersistentIdentity()
        {
            var first = global::RazorEngine.Compilation.ReferenceResolver.CompilerReference.From(typeof(string).Assembly);
            var second = global::RazorEngine.Compilation.ReferenceResolver.CompilerReference.From(typeof(TemplateBase).Assembly);
            var forward = PersistentCompilationIdentity.Create("source", null, "key", typeof(string),
                typeof(TemplateBase<>), new[] { first, second });
            var reversed = PersistentCompilationIdentity.Create("source", null, "key", typeof(string),
                typeof(TemplateBase<>), new[] { second, first });
            Assert.That(reversed, Is.EqualTo(forward));
            var different = PersistentCompilationIdentity.Create("source", null, "key", typeof(string),
                typeof(TemplateBase<>), new[] { first });
            Assert.That(different, Is.Not.EqualTo(forward));
        }

        [Test]
        public void VerboseCacheDiagnosticsReportSourceAndReferenceFingerprints()
        {
            var diagnostics = PersistentCompilationIdentity.Diagnostics;
            var previousLevel = diagnostics.Switch.Level;
            using (var output = new StringWriter())
            using (var listener = new System.Diagnostics.TextWriterTraceListener(output))
            {
                diagnostics.Listeners.Add(listener);
                try
                {
                    diagnostics.Switch.Level = System.Diagnostics.SourceLevels.Verbose;
                    var reference = global::RazorEngine.Compilation.ReferenceResolver.CompilerReference.From(typeof(string).Assembly);
                    var identity = PersistentCompilationIdentity.Create("private source text", null, "key", typeof(string),
                        typeof(TemplateBase<>), new[] { reference });
                    var log = output.ToString();
                    Assert.That(log, Does.Contain(identity));
                    Assert.That(log, Does.Contain("generated source SHA-256"));
                    Assert.That(log, Does.Contain(Path.GetFileName(typeof(string).Assembly.Location)));
                    Assert.That(log, Does.Not.Contain("private source text"));
                }
                finally
                {
                    diagnostics.Switch.Level = previousLevel;
                    diagnostics.Listeners.Remove(listener);
                }
            }
        }

        [Test]
        public void ChangedReferencesRejectTheExistingStableSlot()
        {
            var first = global::RazorEngine.Compilation.ReferenceResolver.CompilerReference.From(typeof(string).Assembly);
            var second = global::RazorEngine.Compilation.ReferenceResolver.CompilerReference.From(typeof(TemplateBase).Assembly);
            var original = PersistentCompilationIdentity.Create("source", null, "key", typeof(string),
                typeof(TemplateBase<>), new[] { first, second });
            var changed = PersistentCompilationIdentity.Create("source", null, "key", typeof(string),
                typeof(TemplateBase<>), new[] { first });
            var slot = PersistentCompilationIdentity.CreateSlot(null, "key", typeof(string), typeof(TemplateBase<>));
            var store = new PersistentAssemblyStore(Path.Combine(siteRoot, "App_Data", "RazorEngine"));
            var payload = File.ReadAllBytes(typeof(TemplateBase<>).Assembly.Location);
            store.Write(slot, original, payload);
            Assert.That(store.TryRead(slot, changed), Is.Null);
            Assert.That(store.TryRead(slot, original), Is.EqualTo(payload));
            Assert.That(GetCacheFiles(), Has.Length.EqualTo(1));
        }

        [Test]
        public void IndependentAppDomainsReusePersistentAssemblyWithoutChangingArtifact()
        {
            const string keyName = "appdomain-persistent-template";
            const string source = "AppDomain cache: one";

            var first = RunInAppDomain(source, keyName);
            Assert.AreEqual(source, first.Output);
            Assert.That(first.CacheFileCount, Is.GreaterThan(0));
            Assert.That(first.GeneratedAssemblyName, Does.StartWith("CompiledRazorTemplates.Dynamic.Cache_"));
            Assert.That(first.TemplateMvid, Is.Not.EqualTo(Guid.Empty));
            Assert.That(first.TemplateMvid, Is.EqualTo(first.ArtifactMvid));

            var second = RunInAppDomain(source, keyName);
            Assert.AreEqual(source, second.Output);
            Assert.That(second.CacheFileCount, Is.EqualTo(first.CacheFileCount),
                "A changed reference set must not silently produce a different artifact.");
            Assert.That(second.GeneratedAssemblyName, Is.EqualTo(first.GeneratedAssemblyName));
            Assert.That(second.ArtifactMvid, Is.EqualTo(first.ArtifactMvid));
            Assert.That(second.TemplateMvid, Is.EqualTo(first.ArtifactMvid),
                "The actual rendered assembly must be the saved artifact, not a fresh compilation with the same name.");
            var files = GetCacheFiles();
            Assert.That(files, Has.Length.EqualTo(1));
            Assert.That(Path.GetFileName(files[0]), Does.StartWith(keyName.Substring(0, 20)));
            Assert.That(Path.GetExtension(files[0]), Is.EqualTo(".dll"));
            Assert.That(AssemblyName.GetAssemblyName(files[0]).Name, Is.EqualTo(first.GeneratedAssemblyName));
        }

        [Test]
        public void AdditionalLoadedAssemblyCurrentlyForcesRecompilationAcrossAppDomains()
        {
            const string key = "changing-reference-set";
            const string source = "unchanged template";
            var first = RunInAppDomain(source, key);
            var additionalAssembly = Path.Combine(Path.GetDirectoryName(typeof(DnnPersistentCacheTests).Assembly.Location), "test", "TestHelper.dll");
            Assert.That(File.Exists(additionalAssembly), Is.True);
            var second = RunInAppDomain(source, key, additionalAssembly);
            Assert.That(second.Output, Is.EqualTo(source));
            Assert.That(second.CacheFileCount, Is.EqualTo(1));
            Assert.That(second.GeneratedAssemblyName, Is.Not.EqualTo(first.GeneratedAssemblyName));
            Assert.That(second.TemplateMvid, Is.Not.EqualTo(first.TemplateMvid));
        }

        [Test]
        public void HostedReferencesReuseAcrossDomainsAndInvalidateWhenConfiguredReferencesChange()
        {
            var additional = Path.Combine(Path.GetDirectoryName(typeof(DnnPersistentCacheTests).Assembly.Location), "test", "TestHelper.dll");
            Assert.That(File.Exists(additional), Is.True);
            var first = CompileHostedInDomain(false, false, additional);
            var second = CompileHostedInDomain(true, false, additional);
            Assert.That(second, Is.EqualTo(first), "An unrelated loaded assembly must not force recompilation.");
            var third = CompileHostedInDomain(true, true, additional);
            Assert.That(third, Is.Not.EqualTo(first), "A configured compiler reference change must force recompilation.");
            Assert.That(GetCacheFiles(), Has.Length.EqualTo(1));
        }

        [Test]
        public void AspNetHostReusesTemplateWhenUnconfiguredAssemblyLoads()
        {
            var bin = Path.Combine(siteRoot, "bin");
            Directory.CreateDirectory(bin);
            var outputDirectory = Path.GetDirectoryName(typeof(DnnPersistentCacheTests).Assembly.Location);
            foreach (var file in Directory.GetFiles(outputDirectory, "*.dll"))
                File.Copy(file, Path.Combine(bin, Path.GetFileName(file)));
            var config = File.ReadAllText(typeof(DnnPersistentCacheTests).Assembly.Location + ".config")
                .Replace("</configuration>", "<system.web><compilation debug='false' targetFramework='4.5.1' /></system.web></configuration>");
            File.WriteAllText(Path.Combine(siteRoot, "web.config"), config);
            var additional = Path.Combine(outputDirectory, "test", "TestHelper.dll");
            var host = (DnnPersistentCacheDomainHelper)System.Web.Hosting.ApplicationHost.CreateApplicationHost(
                typeof(DnnPersistentCacheDomainHelper), "/", siteRoot);
            try
            {
                var first = host.CompileInAspNetHost(siteRoot, null);
                var second = host.CompileInAspNetHost(siteRoot, additional);
                Assert.That(second.Output, Is.EqualTo(first.Output));
                Assert.That(second.TemplateMvid, Is.EqualTo(first.TemplateMvid));
                Assert.That(second.ArtifactMvid, Is.EqualTo(first.TemplateMvid));
                Assert.That(GetCacheFiles(), Has.Length.EqualTo(1));
            }
            finally
            {
                host.UnloadAspNetHost();
            }
        }

        [Test]
        public void IndependentServiceResolvesDynamicTemplateFromDiskCache()
        {
            const string keyName = "persistent-dynamic-template";
            const string source = "Disk cached @Model.Name";
            var firstConfig = new TemplateServiceConfiguration();
            Guid firstMvid;
            Guid artifactMvid;
            using (var first = RazorEngineService.Create(firstConfig))
            {
                Assert.AreEqual("Disk cached value", first.RunCompile(source, keyName, null, new { Name = "value" }));
                var template = DnnPersistentCacheTestInspection.GetTemplate(firstConfig, first, keyName);
                firstMvid = template.TemplateAssembly.ManifestModule.ModuleVersionId;
                artifactMvid = DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, template);
            }
            Assert.That(firstMvid, Is.EqualTo(artifactMvid));
            var fileCount = DnnPersistentCacheTestInspection.CacheFileCount(siteRoot);
            Assert.That(fileCount, Is.GreaterThan(0));

            var secondConfig = new TemplateServiceConfiguration();
            using (var second = RazorEngineService.Create(secondConfig))
            {
                Assert.AreEqual("Disk cached loaded", second.RunCompile(source, keyName, null, new { Name = "loaded" }));
                var template = DnnPersistentCacheTestInspection.GetTemplate(secondConfig, second, keyName);
                Assert.That(template.TemplateAssembly.ManifestModule.ModuleVersionId, Is.EqualTo(artifactMvid),
                    "The actual rendered assembly must be the saved artifact, not a fresh compilation.");
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, template), Is.EqualTo(artifactMvid));
            }
            Assert.That(DnnPersistentCacheTestInspection.CacheFileCount(siteRoot), Is.EqualTo(fileCount));
        }

        [Test]
        public void PrewarmingReusesPersistentAssemblyWithoutExecutingTemplate()
        {
            const string key = "prewarm-template";
            const string source = "@{ throw new System.InvalidOperationException(\"must not execute\"); }";
            var firstConfig = new TemplateServiceConfiguration();
            Guid firstMvid;
            using (var first = RazorEngineService.Create(firstConfig))
            {
                first.CompileOrLoad(new LoadedTemplateSource(source), key);
                firstMvid = DnnPersistentCacheTestInspection.GetTemplate(firstConfig, first, key)
                    .TemplateAssembly.ManifestModule.ModuleVersionId;
            }
            var secondConfig = new TemplateServiceConfiguration();
            using (var second = RazorEngineService.Create(secondConfig))
            {
                second.CompileOrLoad(new LoadedTemplateSource(source), key);
                var cached = DnnPersistentCacheTestInspection.GetTemplate(secondConfig, second, key);
                Assert.That(cached.TemplateAssembly.ManifestModule.ModuleVersionId, Is.EqualTo(firstMvid));
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, cached), Is.EqualTo(firstMvid));
            }
            Assert.That(GetCacheFiles(), Has.Length.EqualTo(1));
        }

        [Test]
        public void PrewarmingRejectsUnsupportedServicesBeforeRegisteringTemplate()
        {
            var service = new Moq.Mock<IRazorEngineService>(Moq.MockBehavior.Strict);
            Assert.Throws<NotSupportedException>(() => service.Object.CompileOrLoad(new LoadedTemplateSource("source"), "key"));
        }

        [Test]
        public void TraceDistinguishesCacheMissHitAndExplicitCompilation()
        {
            using (var output = new StringWriter())
            using (var listener = new System.Diagnostics.TextWriterTraceListener(output))
            {
                System.Diagnostics.Trace.Listeners.Add(listener);
                try
                {
                    using (var first = RazorEngineService.Create(new TemplateServiceConfiguration()))
                        Assert.AreEqual("trace content", first.RunCompile("trace content", "trace-key"));
                    using (var second = RazorEngineService.Create(new TemplateServiceConfiguration()))
                    {
                        Assert.AreEqual("trace content", second.RunCompile("trace content", "trace-key"));
                        second.Compile("trace content", "trace-key");
                    }
                    listener.Flush();
                    var log = output.ToString();
                    Assert.That(log, Does.Contain("RazorEngine persistent cache miss:"));
                    Assert.That(log, Does.Contain("RazorEngine persistent cache hit:"));
                    Assert.That(log, Does.Contain("RazorEngine persistent cache bypass: explicit Compile"));
                }
                finally
                {
                    System.Diagnostics.Trace.Listeners.Remove(listener);
                }
            }
        }

        [Test]
        public void FileBackedTemplateAndIncludeReflectCurrentFiles()
        {
            var templateRoot = Path.Combine(siteRoot, "Templates");
            Directory.CreateDirectory(templateRoot);
            var parentPath = Path.Combine(templateRoot, "parent.cshtml");
            var childPath = Path.Combine(templateRoot, "child.cshtml");
            File.WriteAllText(parentPath, "Parent:@Include(\"child\")");
            File.WriteAllText(childPath, "OldChild");

            string firstOutput;
            using (var first = CreateFileService(templateRoot))
            {
                firstOutput = first.RunCompile(parentPath);
            }
            Assert.AreEqual("Parent:OldChild", firstOutput);

            File.WriteAllText(childPath, "NewChild");
            string includeOutput;
            using (var second = CreateFileService(templateRoot))
            {
                includeOutput = second.RunCompile(parentPath);
            }
            Assert.AreEqual("Parent:NewChild", includeOutput);

            var config = new TemplateServiceConfiguration
            {
                TemplateManager = new ResolvePathTemplateManager(new[] { templateRoot })
            };
            using (var third = RazorEngineService.Create(config))
            {
                Assert.AreEqual("Parent:NewChild", third.RunCompile(parentPath));
                var original = DnnPersistentCacheTestInspection.GetTemplate(config, third, parentPath)
                    .TemplateAssembly.ManifestModule.ModuleVersionId;
                File.WriteAllText(parentPath, "ChangedParent:@Include(\"child\")");
                Assert.AreEqual("ChangedParent:NewChild", third.RunCompile(parentPath));
                var changed = DnnPersistentCacheTestInspection.GetTemplate(config, third, parentPath)
                    .TemplateAssembly.ManifestModule.ModuleVersionId;
                Assert.That(changed, Is.Not.EqualTo(original));
            }
        }

        [Test]
        public void ChangedSourceReplacesTheSameStableCacheFile()
        {
            const string key = "stable-template-key";
            string path;
            Guid oldMvid;
            using (var first = RazorEngineService.Create(new TemplateServiceConfiguration()))
            {
                Assert.AreEqual("old", first.RunCompile("old", key));
                path = GetCacheFiles()[0];
                oldMvid = Assembly.Load(File.ReadAllBytes(path)).ManifestModule.ModuleVersionId;
            }
            using (var second = RazorEngineService.Create(new TemplateServiceConfiguration()))
                Assert.AreEqual("new", second.RunCompile("new", key));
            var files = GetCacheFiles();
            Assert.That(files, Is.EqualTo(new[] { path }));
            var newMvid = Assembly.Load(File.ReadAllBytes(path)).ManifestModule.ModuleVersionId;
            Assert.That(newMvid, Is.Not.EqualTo(oldMvid));
            var thirdConfig = new TemplateServiceConfiguration();
            using (var third = RazorEngineService.Create(thirdConfig))
            {
                Assert.AreEqual("new", third.RunCompile("new", key));
                Assert.That(DnnPersistentCacheTestInspection.GetTemplate(thirdConfig, third, key)
                    .TemplateAssembly.ManifestModule.ModuleVersionId, Is.EqualTo(newMvid));
            }
            Assert.That(GetCacheFiles(), Is.EqualTo(new[] { path }));
        }

        [Test]
        public void ConcurrentWritersPublishACompleteDllInOneSlot()
        {
            var root = Path.Combine(siteRoot, "App_Data", "RazorEngine");
            var store = new PersistentAssemblyStore(root);
            var slot = PersistentCompilationIdentity.CreateSlot(null, "concurrent-template", typeof(string), typeof(TemplateBase<>));
            var payload = File.ReadAllBytes(typeof(TemplateBase<>).Assembly.Location);
            System.Threading.Tasks.Parallel.For(0, 8, i => store.Write(slot, "fingerprint", payload));
            Assert.That(store.TryRead(slot, "fingerprint"), Is.EqualTo(payload));
            var files = GetCacheFiles();
            Assert.That(files, Has.Length.EqualTo(1));
            Assert.That(AssemblyName.GetAssemblyName(files[0]).Name, Is.EqualTo(typeof(TemplateBase<>).Assembly.GetName().Name));
        }

        [Test]
        public void CleanupRemovesOnlyStaleOwnedCacheFiles()
        {
            var root = Path.Combine(siteRoot, "App_Data", "RazorEngine");
            var store = new PersistentAssemblyStore(root);
            var slot = PersistentCompilationIdentity.CreateSlot(null, "cleanup-template", typeof(string), typeof(TemplateBase<>));
            var payload = File.ReadAllBytes(typeof(TemplateBase<>).Assembly.Location);
            store.Write(slot, "fingerprint", payload);
            var cachePath = Path.Combine(root, "Cache");
            var staleDll = Path.Combine(cachePath, slot + ".dll");
            var staging = Path.Combine(cachePath, slot.Substring(slot.Length - 64) + "." + Guid.NewGuid().ToString("N") + ".tmp");
            var unrelated = Path.Combine(cachePath, "legacy-entry");
            File.WriteAllText(staging, "interrupted");
            File.WriteAllText(unrelated, "unrelated");
            File.SetLastWriteTimeUtc(staleDll, DateTime.UtcNow.AddDays(-31));
            File.SetLastWriteTimeUtc(staging, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(unrelated, DateTime.UtcNow.AddDays(-31));
            store.CleanupStale();
            Assert.That(File.Exists(staleDll), Is.False);
            Assert.That(File.Exists(staging), Is.False);
            Assert.That(File.Exists(unrelated), Is.True);
        }

        [Test]
        public void DeletedOrCorruptCacheEntriesAreSafelyRecompiled()
        {
            const string keyName = "cache-recovery-template";
            const string source = "Recovered:@(1 + 1)";
            var firstConfig = new TemplateServiceConfiguration();
            Guid firstMvid;
            string assemblyName;
            using (var first = RazorEngineService.Create(firstConfig))
            {
                Assert.AreEqual("Recovered:2", first.RunCompile(source, keyName));
                var template = DnnPersistentCacheTestInspection.GetTemplate(firstConfig, first, keyName);
                firstMvid = template.TemplateAssembly.ManifestModule.ModuleVersionId;
                assemblyName = template.TemplateAssembly.GetName().Name;
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, template), Is.EqualTo(firstMvid));
            }
            Assert.That(GetCacheFiles(), Is.Not.Empty);
            foreach (var cacheFile in GetCacheFiles())
                File.WriteAllBytes(cacheFile, new byte[] { 1, 2, 3, 4 });

            var corruptConfig = new TemplateServiceConfiguration();
            Guid corruptRecoveryMvid;
            using (var corruptRecovery = RazorEngineService.Create(corruptConfig))
            {
                Assert.AreEqual("Recovered:2", corruptRecovery.RunCompile(source, keyName));
                var template = DnnPersistentCacheTestInspection.GetTemplate(corruptConfig, corruptRecovery, keyName);
                corruptRecoveryMvid = template.TemplateAssembly.ManifestModule.ModuleVersionId;
                Assert.That(template.TemplateAssembly.GetName().Name, Is.EqualTo(assemblyName),
                    "The test must recover the same cache identity, not miss because the reference set changed.");
                Assert.That(corruptRecoveryMvid, Is.Not.EqualTo(firstMvid));
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, template), Is.EqualTo(corruptRecoveryMvid));
            }
            Assert.That(GetCacheFiles(), Is.Not.Empty);
            foreach (var cacheFile in GetCacheFiles())
                File.Delete(cacheFile);

            var deletedConfig = new TemplateServiceConfiguration();
            using (var deletedRecovery = RazorEngineService.Create(deletedConfig))
            {
                Assert.AreEqual("Recovered:2", deletedRecovery.RunCompile(source, keyName));
                var template = DnnPersistentCacheTestInspection.GetTemplate(deletedConfig, deletedRecovery, keyName);
                var deletedRecoveryMvid = template.TemplateAssembly.ManifestModule.ModuleVersionId;
                Assert.That(template.TemplateAssembly.GetName().Name, Is.EqualTo(assemblyName));
                Assert.That(deletedRecoveryMvid, Is.Not.EqualTo(corruptRecoveryMvid));
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, template), Is.EqualTo(deletedRecoveryMvid));
            }
            Assert.That(GetCacheFiles(), Is.Not.Empty);
        }

        [Test]
        public void DynamicTemplateContentChangesOnSameService()
        {
            const string keyName = "changing-dynamic-template";
            var config = new TemplateServiceConfiguration();
            using (var service = RazorEngineService.Create(config))
            {
                Assert.AreEqual("Dynamic old", service.RunCompile("Dynamic old", keyName));
                var oldMvid = DnnPersistentCacheTestInspection.GetTemplate(config, service, keyName)
                    .TemplateAssembly.ManifestModule.ModuleVersionId;
                Assert.AreEqual("Dynamic new", service.RunCompile("Dynamic new", keyName));
                var newMvid = DnnPersistentCacheTestInspection.GetTemplate(config, service, keyName)
                    .TemplateAssembly.ManifestModule.ModuleVersionId;
                Assert.That(newMvid, Is.Not.EqualTo(oldMvid));
            }
        }

        [Test]
        public void DifferentModelTypesHaveSeparateCacheEntries()
        {
            var config = new TemplateServiceConfiguration();
            using (var service = RazorEngineService.Create(config))
            {
                Assert.AreEqual("42", service.RunCompile("@Model", "model-key", typeof(int), 42));
                Assert.AreEqual("text", service.RunCompile("@Model", "model-key", typeof(string), "text"));
                ICompiledTemplate integerTemplate;
                ICompiledTemplate stringTemplate;
                var key = service.GetKey("model-key");
                Assert.IsTrue(config.CachingProvider.TryRetrieveTemplate(key, typeof(int), out integerTemplate));
                Assert.IsTrue(config.CachingProvider.TryRetrieveTemplate(key, typeof(string), out stringTemplate));
                Assert.That(integerTemplate.TemplateAssembly.ManifestModule.ModuleVersionId,
                    Is.Not.EqualTo(stringTemplate.TemplateAssembly.ManifestModule.ModuleVersionId));
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, integerTemplate),
                    Is.EqualTo(integerTemplate.TemplateAssembly.ManifestModule.ModuleVersionId));
                Assert.That(DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, stringTemplate),
                    Is.EqualTo(stringTemplate.TemplateAssembly.ManifestModule.ModuleVersionId));
            }
            Assert.That(GetCacheFiles(), Has.Length.EqualTo(2));
        }

        [Test]
        public void DebugCompilationWritesUnderDnnDebug()
        {
            var current = AppDomain.CurrentDomain;
            var domain = AppDomain.CreateDomain("TestDomain.Debug." + Guid.NewGuid().ToString("N"),
                current.Evidence, current.SetupInformation);
            try
            {
                var handle = Activator.CreateInstanceFrom(domain,
                    typeof(DnnPersistentCacheDomainHelper).Assembly.ManifestModule.FullyQualifiedName,
                    typeof(DnnPersistentCacheDomainHelper).FullName);
                using (var helper = (DnnPersistentCacheDomainHelper)handle.Unwrap())
                {
                    var path = helper.CompileDebug(siteRoot);
                    Assert.That(path, Does.StartWith(Path.Combine(siteRoot, "App_Data", "RazorEngine", "Debug")));
                }
            }
            finally
            {
                AppDomain.Unload(domain);
            }
        }

        [Test]
        public void CodeDomDebugArtifactsAreSeparatedFromScratch()
        {
            var current = AppDomain.CurrentDomain;
            var domain = AppDomain.CreateDomain("TestDomain.CodeDomDebug." + Guid.NewGuid().ToString("N"),
                current.Evidence, current.SetupInformation);
            try
            {
                var handle = Activator.CreateInstanceFrom(domain,
                    typeof(DnnPersistentCacheDomainHelper).Assembly.ManifestModule.FullyQualifiedName,
                    typeof(DnnPersistentCacheDomainHelper).FullName);
                using (var helper = (DnnPersistentCacheDomainHelper)handle.Unwrap())
                {
                    var path = helper.CompileCodeDomDebug(siteRoot);
                    Assert.That(path, Does.StartWith(Path.Combine(siteRoot, "App_Data", "RazorEngine", "Debug")));
                }
            }
            finally
            {
                AppDomain.Unload(domain);
            }
        }

        [Test]
        public void DebugCompilationFailureCleansDnnWorkingDirectory()
        {
            var config = new TemplateServiceConfiguration { Debug = true };
            using (var service = RazorEngineService.Create(config))
            {
                var error = Assert.Throws<TemplateCompilationException>(() =>
                    service.RunCompile("@{ this.IsNotAValidMember(); }", "invalid-debug-template"));
                Assert.That(error.SourceCode, Does.Contain("IsNotAValidMember"));
                Assert.That(error.CompilationData.TmpFolder,
                    Does.StartWith(Path.Combine(siteRoot, "App_Data", "RazorEngine", "Debug")));
                Assert.That(Directory.Exists(error.CompilationData.TmpFolder), Is.False);
            }
        }

        [Test]
        public void CodeDomNonDebugUsesAndCleansDnnScratchDirectory()
        {
            var config = new TemplateServiceConfiguration
            {
                Debug = false,
                CompilerServiceFactory = new DefaultCompilerServiceFactory()
            };
            var scratch = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Temp");
            using (var service = RazorEngineService.Create(config))
            {
                Assert.AreEqual("scratch output", service.RunCompile("scratch output", "scratch-success"));
                Assert.That(Directory.Exists(scratch), Is.True);
                Assert.That(Directory.GetDirectories(scratch), Is.Empty);
                Assert.Throws<TemplateCompilationException>(() =>
                    service.RunCompile("@{ this.IsNotAValidMember(); }", "scratch-failure"));
                Assert.That(Directory.GetDirectories(scratch), Is.Empty);
                Assert.That(Directory.Exists(Path.Combine(siteRoot, "App_Data", "RazorEngine", "Debug")), Is.False);
            }
        }

        [Test]
        public void CodeDomDebugFailureCleansDnnWorkingDirectory()
        {
            var config = new TemplateServiceConfiguration
            {
                Debug = true,
                CompilerServiceFactory = new DefaultCompilerServiceFactory()
            };
            using (var service = RazorEngineService.Create(config))
            {
                var error = Assert.Throws<TemplateCompilationException>(() =>
                    service.RunCompile("@{ this.IsNotAValidMember(); }", "invalid-codedom-template"));
                Assert.That(error.SourceCode, Does.Contain("IsNotAValidMember"));
                Assert.That(error.CompilationData.TmpFolder,
                    Does.StartWith(Path.Combine(siteRoot, "App_Data", "RazorEngine", "Debug")));
                Assert.That(Directory.Exists(error.CompilationData.TmpFolder), Is.False);
                var scratch = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Temp");
                Assert.That(Directory.Exists(scratch), Is.True);
                Assert.That(Directory.GetDirectories(scratch), Is.Empty);
            }
        }

        [Test]
        public void CleanupDoesNotDeleteAWorkingDirectoryHeldByAnotherOwner()
        {
            var temp = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Temp");
            var name = "process-1234-" + Guid.NewGuid().ToString("N");
            var working = Path.Combine(temp, name);
            Directory.CreateDirectory(working);
            var marker = Path.Combine(working, ".razorengine-owner");
            File.WriteAllText(marker, "RazorEngine DNN temporary directory: " + name);
            File.SetCreationTimeUtc(marker, DateTime.UtcNow.AddDays(-2));
            using (new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                DnnTemporaryDirectories.CleanupStale();
                Assert.That(Directory.Exists(working), Is.True);
            }
            DnnTemporaryDirectories.CleanupStale();
            Assert.That(Directory.Exists(working), Is.False);
        }

        [Test]
        public void ExplicitCompileCompilesFreshAndChangesOutput()
        {
            const string keyName = "explicit-fresh-template";
            var config = new TemplateServiceConfiguration();
            using (var service = RazorEngineService.Create(config))
            {
                Assert.AreEqual("Explicit old", service.RunCompile("Explicit old", keyName));
                var cached = DnnPersistentCacheTestInspection.GetTemplate(config, service, keyName);
                var artifactMvid = DnnPersistentCacheTestInspection.ReadArtifactMvid(siteRoot, cached);
                Assert.That(cached.TemplateAssembly.ManifestModule.ModuleVersionId, Is.EqualTo(artifactMvid));

                service.Compile("Explicit old", keyName);
                var fresh = DnnPersistentCacheTestInspection.GetTemplate(config, service, keyName);
                Assert.That(fresh.TemplateAssembly.ManifestModule.ModuleVersionId, Is.Not.EqualTo(artifactMvid),
                    "Explicit Compile should compile fresh even when the persistent artifact exists.");
                Assert.AreEqual("Explicit old", service.RunCompile(keyName));

                service.Compile("Explicit fresh", keyName);
                Assert.AreEqual("Explicit fresh", service.RunCompile(keyName));
            }
        }

        private DnnPersistentCacheDomainResult RunInAppDomain(string source, string keyName, string additionalAssemblyPath = null)
        {
            var current = AppDomain.CurrentDomain;
            var appDomain = AppDomain.CreateDomain(
                "TestDomain.DnnPersistentCache." + Guid.NewGuid().ToString("N"),
                current.Evidence,
                current.SetupInformation);
            try
            {
                ObjectHandle handle = Activator.CreateInstanceFrom(
                    appDomain,
                    typeof(DnnPersistentCacheDomainHelper).Assembly.ManifestModule.FullyQualifiedName,
                    typeof(DnnPersistentCacheDomainHelper).FullName);
                using (var helper = (DnnPersistentCacheDomainHelper)handle.Unwrap())
                {
                    return helper.Compile(siteRoot, source, keyName, additionalAssemblyPath);
                }
            }
            finally
            {
                AppDomain.Unload(appDomain);
            }
        }

        private Guid CompileHostedInDomain(bool loadAdditional, bool configureAdditional, string additionalPath)
        {
            var current = AppDomain.CurrentDomain;
            var domain = AppDomain.CreateDomain("TestDomain.HostedReferences." + Guid.NewGuid().ToString("N"),
                current.Evidence, current.SetupInformation);
            try
            {
                var handle = Activator.CreateInstanceFrom(domain, typeof(DnnPersistentCacheDomainHelper).Assembly.Location,
                    typeof(DnnPersistentCacheDomainHelper).FullName);
                using (var helper = (DnnPersistentCacheDomainHelper)handle.Unwrap())
                    return helper.CompileWithHostedReferences(siteRoot, loadAdditional, configureAdditional, additionalPath);
            }
            finally
            {
                AppDomain.Unload(domain);
            }
        }

        private IRazorEngineService CreateFileService(string templateRoot)
        {
            var config = new TemplateServiceConfiguration
            {
                Debug = false,
                TemplateManager = new ResolvePathTemplateManager(new[] { templateRoot })
            };
            return RazorEngineService.Create(config);
        }

        private string[] GetCacheFiles()
        {
            var cacheRoot = Path.Combine(siteRoot, "App_Data", "RazorEngine", "Cache");
            return Directory.Exists(cacheRoot)
                ? Directory.GetFiles(cacheRoot, "*", SearchOption.AllDirectories)
                : new string[0];
        }

    }
}
