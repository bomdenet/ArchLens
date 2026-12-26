using ArchLens.Analysis;
using ArchLens.Extraction.Roslyn;
using ArchLens.Model;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace ArchLens.Tests;

public sealed class MultiContainerDiTests
{
    private static CSharpCompilation CreateCompilation(params (string Path, string Code)[] sources)
    {
        var trees = sources
            .Select(s => CSharpSyntaxTree.ParseText(s.Code, path: s.Path))
            .ToList();

        var refs = new[]
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Attribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(System.Reflection.Assembly).Assembly.Location)
        };

        return CSharpCompilation.Create(
            "DiTestAsm",
            trees,
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static List<DiRegistration> ExtractAll(CSharpCompilation compilation, bool includeGenerated = false)
    {
        var models = new Dictionary<SyntaxTree, SemanticModel>();
        SemanticModel GetModel(SyntaxTree t) => models.TryGetValue(t, out var sm) ? sm : models[t] = compilation.GetSemanticModel(t);
        var (regs, _, _) = DiRegistrationExtractor.Extract(compilation, "DiTestAsm", "/repo", GetModel, includeGenerated);
        return regs;
    }

    [Fact]
    public void Scrutor_ExtractsScannedServicesAndLifetimes()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Stubs.cs", """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                }
                namespace Scrutor
                {
                    using System;
                    using Microsoft.Extensions.DependencyInjection;
                    public enum RegistrationStrategy { Throw, Skip }
                    public static class ServiceCollectionExtensions
                    {
                        public static IServiceCollection Scan(this IServiceCollection services, Action<ITypeSourceSelector> action) => services;
                    }
                    public interface ITypeSourceSelector
                    {
                        IImplementationTypeSelector FromAssemblyOf<T>();
                    }
                    public interface IImplementationTypeSelector
                    {
                        IServiceTypeSelector AddClasses(bool publicOnly = true);
                        IServiceTypeSelector AddClasses(Action<IImplementationTypeFilter> action, bool publicOnly = true);
                    }
                    public interface IImplementationTypeFilter
                    {
                        IImplementationTypeFilter AssignableTo<T>();
                    }
                    public interface IServiceTypeSelector
                    {
                        ILifetimeSelector AsImplementedInterfaces();
                        ILifetimeSelector AsSelf();
                        ILifetimeSelector AsMatchingInterface();
                        IServiceTypeSelector UsingRegistrationStrategy(RegistrationStrategy strategy);
                    }
                    public interface ILifetimeSelector
                    {
                        IServiceTypeSelector WithSingletonLifetime();
                        IServiceTypeSelector WithScopedLifetime();
                        IServiceTypeSelector WithTransientLifetime();
                    }
                }
                """),
            ("/repo/src/App.cs", """
                using Microsoft.Extensions.DependencyInjection;
                using Scrutor;

                namespace Demo.Scrutor;
                public interface IClock { }
                public sealed class Clock : IClock { }
                public interface IRepository { }
                public interface IOrderRepository : IRepository { }
                public sealed class OrderRepository : IOrderRepository { }

                public static class Registration
                {
                    public static void Configure(IServiceCollection services)
                    {
                        services.Scan(scan => scan
                            .FromAssemblyOf<Clock>()
                            .AddClasses(c => c.AssignableTo<IRepository>())
                            .AsImplementedInterfaces()
                            .WithScopedLifetime()
                            .AddClasses(c => c.AssignableTo<IClock>())
                            .AsMatchingInterface()
                            .WithSingletonLifetime());
                    }
                }
                """));

        var regs = ExtractAll(compilation);

        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Scrutor.IOrderRepository" &&
            r.ImplementationTypeId == "Demo.Scrutor.OrderRepository" &&
            r.Lifetime == ServiceLifetimeKind.Scoped &&
            r.ContainerScope is null);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Scrutor.IRepository" &&
            r.ImplementationTypeId == "Demo.Scrutor.OrderRepository" &&
            r.Lifetime == ServiceLifetimeKind.Scoped);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Scrutor.IClock" &&
            r.ImplementationTypeId == "Demo.Scrutor.Clock" &&
            r.Lifetime == ServiceLifetimeKind.Singleton);
    }

    [Fact]
    public void Autofac_ExtractsTypesGenericsKeyedAndLifetimes()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Stubs.cs", """
                using System;
                namespace Autofac
                {
                    public interface IComponentContext { }
                    public class ContainerBuilder
                    {
                        public IRegistrationBuilder RegisterType<T>() => new RegistrationBuilder();
                        public IRegistrationBuilder RegisterType(Type t) => new RegistrationBuilder();
                        public IRegistrationBuilder RegisterGeneric(Type t) => new RegistrationBuilder();
                        public IRegistrationBuilder Register<T>(Func<IComponentContext, T> fn) => new RegistrationBuilder();
                        public IRegistrationBuilder RegisterInstance<T>(T instance) => new RegistrationBuilder();
                    }
                    public interface IRegistrationBuilder
                    {
                        IRegistrationBuilder As<T>();
                        IRegistrationBuilder As(Type t);
                        IRegistrationBuilder AsSelf();
                        IRegistrationBuilder AsImplementedInterfaces();
                        IRegistrationBuilder Keyed<T>(object key);
                        IRegistrationBuilder Named<T>(string name);
                        IRegistrationBuilder SingleInstance();
                        IRegistrationBuilder InstancePerLifetimeScope();
                        IRegistrationBuilder InstancePerDependency();
                        IRegistrationBuilder PreserveExistingDefaults();
                    }
                    internal sealed class RegistrationBuilder : IRegistrationBuilder
                    {
                        public IRegistrationBuilder As<T>() => this;
                        public IRegistrationBuilder As(Type t) => this;
                        public IRegistrationBuilder AsSelf() => this;
                        public IRegistrationBuilder AsImplementedInterfaces() => this;
                        public IRegistrationBuilder Keyed<T>(object key) => this;
                        public IRegistrationBuilder Named<T>(string name) => this;
                        public IRegistrationBuilder SingleInstance() => this;
                        public IRegistrationBuilder InstancePerLifetimeScope() => this;
                        public IRegistrationBuilder InstancePerDependency() => this;
                        public IRegistrationBuilder PreserveExistingDefaults() => this;
                    }
                }
                """),
            ("/repo/src/App.cs", """
                using Autofac;

                namespace Demo.Autofac;
                public interface ICache { }
                public sealed class MemoryCache : ICache { }
                public interface IUnitOfWork { }
                public sealed class EfUnitOfWork : IUnitOfWork { }
                public interface IRepo<T> { }
                public sealed class SqlRepo<T> : IRepo<T> { }
                public sealed class Worker { }

                public static class Composition
                {
                    public static void Configure(ContainerBuilder builder)
                    {
                        builder.RegisterType<MemoryCache>().As<ICache>().SingleInstance();
                        builder.RegisterType<EfUnitOfWork>().Keyed<IUnitOfWork>("primary").InstancePerLifetimeScope();
                        builder.RegisterGeneric(typeof(SqlRepo<>)).As(typeof(IRepo<>)).InstancePerLifetimeScope();
                        builder.RegisterType<Worker>();
                        builder.Register<ICache>(_ => new MemoryCache()).SingleInstance();
                        builder.RegisterInstance(new Worker());
                    }
                }
                """));

        var regs = ExtractAll(compilation);

        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Autofac.ICache" &&
            r.ImplementationTypeId == "Demo.Autofac.MemoryCache" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ContainerScope is null);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Autofac.IUnitOfWork" &&
            r.ImplementationTypeId == "Demo.Autofac.EfUnitOfWork" &&
            r.Lifetime == ServiceLifetimeKind.Scoped &&
            r.ServiceKey == "primary");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Autofac.IRepo<T>" &&
            r.ImplementationTypeId == "Demo.Autofac.SqlRepo<T>" &&
            r.Lifetime == ServiceLifetimeKind.Scoped);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Autofac.Worker" &&
            r.ImplementationTypeId == "Demo.Autofac.Worker" &&
            r.Lifetime == ServiceLifetimeKind.Transient);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Autofac.Worker" &&
            r.ImplementationTypeId == "Demo.Autofac.Worker" &&
            r.IsFactoryOrInstance &&
            r.Lifetime == ServiceLifetimeKind.Singleton);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Autofac.ICache" &&
            r.IsFactoryOrInstance &&
            r.Lifetime == ServiceLifetimeKind.Singleton);
    }

    [Fact]
    public void Lamar_ExtractsForUseAddAndLifetimes()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Stubs.cs", """
                using System;
                namespace Lamar
                {
                    public class ServiceRegistry
                    {
                        public InstanceExpression For<T>() => new();
                        public InstanceExpression ForSingletonOf<T>() => new();
                        public InstanceExpression ForScopedOf<T>() => new();
                        public InstanceExpression ForTransientOf<T>() => new();
                    }
                    public sealed class InstanceExpression
                    {
                        public ConfiguredInstance Use<T>() => new();
                        public ConfiguredInstance Use<T>(Func<object, T> factory) => new();
                        public ConfiguredInstance Use(Type t) => new();
                        public ConfiguredInstance Use(Func<object, object> factory) => new();
                        public ConfiguredInstance Add<T>() => new();
                        public InstanceExpression Singleton() => this;
                    }
                    public sealed class ConfiguredInstance
                    {
                        public ConfiguredInstance Singleton() => this;
                        public ConfiguredInstance Scoped() => this;
                        public ConfiguredInstance Transient() => this;
                        public ConfiguredInstance Named(string name) => this;
                        public ConfiguredInstance Add<T>() => this;
                    }
                }
                """),
            ("/repo/src/App.cs", """
                using Lamar;

                namespace Demo.Lamar;
                public interface IClock { }
                public sealed class SystemClock : IClock { }
                public interface ISession { }
                public sealed class DbSession : ISession { }
                public interface ISender { }
                public sealed class EmailSender : ISender { }
                public sealed class SmsSender : ISender { }
                public sealed class SelfWorker { }

                public sealed class AppRegistry : ServiceRegistry
                {
                    public AppRegistry()
                    {
                        ForSingletonOf<IClock>().Use<SystemClock>();
                        For<ISession>().Use<DbSession>().Scoped();
                        For<ISender>().Add<EmailSender>().Named("email").Singleton().Add<SmsSender>().Named("sms").Transient();
                        For<IClock>().Use<SystemClock>(_ => new SystemClock());
                        For<SelfWorker>().Singleton();
                    }
                }
                """));

        var regs = ExtractAll(compilation);

        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Lamar.IClock" &&
            r.ImplementationTypeId == "Demo.Lamar.SystemClock" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ContainerScope is null);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Lamar.ISession" &&
            r.ImplementationTypeId == "Demo.Lamar.DbSession" &&
            r.Lifetime == ServiceLifetimeKind.Scoped);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Lamar.ISender" &&
            r.ImplementationTypeId == "Demo.Lamar.EmailSender" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ServiceKey == "email");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Lamar.ISender" &&
            r.ImplementationTypeId == "Demo.Lamar.SmsSender" &&
            r.Lifetime == ServiceLifetimeKind.Transient &&
            r.ServiceKey == "sms");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Lamar.IClock" &&
            r.ImplementationTypeId == "Demo.Lamar.SystemClock" &&
            r.IsFactoryOrInstance);
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Lamar.SelfWorker" &&
            r.ImplementationTypeId == "Demo.Lamar.SelfWorker" &&
            r.Lifetime == ServiceLifetimeKind.Singleton);
    }

    [Fact]
    public void PureDi_ExtractsSetupBindingsAndLifetimesWithScope()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Stubs.cs", """
                using System;
                namespace Pure.DI
                {
                    public enum Lifetime { Transient, Singleton, PerResolve, PerBlock, Scoped }
                    public static class DI
                    {
                        public static SetupBuilder Setup(string name) => new();
                    }
                    public sealed class SetupBuilder
                    {
                        public BindingBuilder Bind<T>(params object[] tags) => new();
                        public BindingBuilder Bind<T1, T2>(params object[] tags) => new();
                        public BindingBuilder Bind() => new();
                        public BindingBuilder RootBind<T>(string name) => new();
                        public BindingBuilder To<T>() => this;
                        public BindingBuilder To<T>(Func<object, T> factory) => this;
                        public BindingBuilder To(Func<object, object> factory) => this;
                        public BindingBuilder As(Lifetime lifetime) => this;
                    }
                    public sealed class BindingBuilder
                    {
                        public BindingBuilder Bind<T>(params object[] tags) => this;
                        public BindingBuilder Bind() => this;
                        public BindingBuilder RootBind<T>(string name) => this;
                        public BindingBuilder As(Lifetime lifetime) => this;
                        public BindingBuilder To<T>() => this;
                        public BindingBuilder To<T>(Func<object, T> factory) => this;
                        public BindingBuilder To(Func<object, object> factory) => this;
                    }
                }
                """),
            ("/repo/src/App.cs", """
                using Pure.DI;

                namespace Demo.PureDi;
                public interface IClock { }
                public interface ITimeSource { }
                public sealed class SystemClock : IClock, ITimeSource { }
                public interface IRepo { }
                public sealed class SqlRepo : IRepo { }
                public sealed class Helper { }
                public sealed class RootApp { }

                public static class Composition
                {
                    public static void Configure() =>
                        DI.Setup("Main")
                            .Bind<IClock, ITimeSource>().As(Lifetime.Singleton).To<SystemClock>()
                            .Bind<IRepo>("primary", "fallback").As(Lifetime.PerResolve).To<SqlRepo>()
                            .RootBind<RootApp>("App").As(Lifetime.Singleton).To<RootApp>()
                            .Bind().To(_ => new Helper());
                }
                """));

        var regs = ExtractAll(compilation);

        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.PureDi.IClock" &&
            r.ImplementationTypeId == "Demo.PureDi.SystemClock" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ContainerScope == "pure.di:Main");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.PureDi.ITimeSource" &&
            r.ImplementationTypeId == "Demo.PureDi.SystemClock" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ContainerScope == "pure.di:Main");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.PureDi.IRepo" &&
            r.ImplementationTypeId == "Demo.PureDi.SqlRepo" &&
            r.Lifetime == ServiceLifetimeKind.Scoped &&
            r.ServiceKey == "primary" &&
            r.ContainerScope == "pure.di:Main");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.PureDi.IRepo" &&
            r.ImplementationTypeId == "Demo.PureDi.SqlRepo" &&
            r.Lifetime == ServiceLifetimeKind.Scoped &&
            r.ServiceKey == "fallback" &&
            r.ContainerScope == "pure.di:Main");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.PureDi.RootApp" &&
            r.ImplementationTypeId == "Demo.PureDi.RootApp" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ServiceKey is null &&
            r.ContainerScope == "pure.di:Main");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.PureDi.Helper" &&
            r.ImplementationTypeId == "Demo.PureDi.Helper" &&
            r.IsFactoryOrInstance &&
            r.Lifetime == ServiceLifetimeKind.Transient &&
            r.ContainerScope == "pure.di:Main");
    }

    [Fact]
    public void Jab_ExtractsGenericAndTypeofLifetimeAttributes()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Stubs.cs", """
                using System;
                namespace Jab
                {
                    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
                    public sealed class ServiceProviderAttribute : Attribute { }

                    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true)]
                    public sealed class SingletonAttribute<TService, TImpl> : Attribute { public string? Name { get; set; } }

                    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true)]
                    public sealed class ScopedAttribute : Attribute
                    {
                        public ScopedAttribute(Type serviceType, Type implType) { }
                        public string? Name { get; set; }
                        public string? Factory { get; set; }
                    }

                    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = true)]
                    public sealed class TransientAttribute<T> : Attribute { }
                }
                """),
            ("/repo/src/App.cs", """
                using Jab;

                namespace Demo.Jab;
                public interface ICache { }
                public sealed class MemoryCache : ICache { }
                public interface ISession { }
                public sealed class DbSession : ISession { }
                public sealed class Worker { }

                [ServiceProvider]
                [Singleton<ICache, MemoryCache>(Name = "mem")]
                [Scoped(typeof(ISession), typeof(DbSession), Factory = "CreateSession")]
                [Transient<Worker>]
                public partial class AppProvider
                {
                    public DbSession CreateSession() => new();
                }
                """));

        var regs = ExtractAll(compilation);

        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Jab.ICache" &&
            r.ImplementationTypeId == "Demo.Jab.MemoryCache" &&
            r.Lifetime == ServiceLifetimeKind.Singleton &&
            r.ServiceKey == "mem" &&
            r.ContainerScope == "jab:Demo.Jab.AppProvider");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Jab.ISession" &&
            r.ImplementationTypeId == "Demo.Jab.DbSession" &&
            r.Lifetime == ServiceLifetimeKind.Scoped &&
            r.IsFactoryOrInstance &&
            r.ContainerScope == "jab:Demo.Jab.AppProvider");
        Assert.Contains(regs, r =>
            r.ServiceTypeId == "Demo.Jab.Worker" &&
            r.ImplementationTypeId == "Demo.Jab.Worker" &&
            r.Lifetime == ServiceLifetimeKind.Transient &&
            r.ContainerScope == "jab:Demo.Jab.AppProvider");
    }

    [Fact]
    public void Autofac_FeedsIntoDiGraphAnalyzerForCaptiveDependencies()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Stubs.cs", """
                namespace Autofac
                {
                    public class ContainerBuilder
                    {
                        public IRegistrationBuilder RegisterType<T>() => new RegistrationBuilder();
                    }
                    public interface IRegistrationBuilder
                    {
                        IRegistrationBuilder As<T>();
                        IRegistrationBuilder SingleInstance();
                        IRegistrationBuilder InstancePerLifetimeScope();
                    }
                    internal sealed class RegistrationBuilder : IRegistrationBuilder
                    {
                        public IRegistrationBuilder As<T>() => this;
                        public IRegistrationBuilder SingleInstance() => this;
                        public IRegistrationBuilder InstancePerLifetimeScope() => this;
                    }
                }
                """),
            ("/repo/src/App.cs", """
                using Autofac;

                namespace Demo.Captive;
                public interface IDb { }
                public sealed class ScopedDb : IDb { }
                public interface IService { }
                public sealed class SingletonSvc : IService
                {
                    public SingletonSvc(IDb db) { }
                }

                public static class Wiring
                {
                    public static void Configure(ContainerBuilder builder)
                    {
                        builder.RegisterType<ScopedDb>().As<IDb>().InstancePerLifetimeScope();
                        builder.RegisterType<SingletonSvc>().As<IService>().SingleInstance();
                    }
                }
                """));

        var regs = ExtractAll(compilation);
        var nodes = new[]
        {
            new CodeNode { Id = "Demo.Captive.IDb", Kind = NodeKind.Type, Name = "IDb", FullName = "Demo.Captive.IDb", Namespace = "Demo.Captive", ProjectName = "DiTestAsm", TypeKind = ArchLens.Model.TypeKind.Interface },
            new CodeNode { Id = "Demo.Captive.ScopedDb", Kind = NodeKind.Type, Name = "ScopedDb", FullName = "Demo.Captive.ScopedDb", Namespace = "Demo.Captive", ProjectName = "DiTestAsm", TypeKind = ArchLens.Model.TypeKind.Class },
            new CodeNode { Id = "Demo.Captive.IService", Kind = NodeKind.Type, Name = "IService", FullName = "Demo.Captive.IService", Namespace = "Demo.Captive", ProjectName = "DiTestAsm", TypeKind = ArchLens.Model.TypeKind.Interface },
            new CodeNode
            {
                Id = "Demo.Captive.SingletonSvc",
                Kind = NodeKind.Type,
                Name = "SingletonSvc",
                FullName = "Demo.Captive.SingletonSvc",
                Namespace = "Demo.Captive",
                ProjectName = "DiTestAsm",
                TypeKind = ArchLens.Model.TypeKind.Class,
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [MetadataKeys.CtorParamTypes] = "Demo.Captive.IDb"
                }
            }
        };
        var graph = new CodeGraph("/repo", nodes, [], new CodeGraphOptions { DiRegistrations = regs });
        var report = DiGraphAnalyzer.Analyze(graph);

        Assert.Contains(report.CaptiveDependencies, c =>
            c.ConsumerTypeId == "Demo.Captive.SingletonSvc" &&
            c.DependencyTypeId == "Demo.Captive.IDb");
    }

    [Fact]
    public void PlainCompilationWithoutContainers_ReturnsNoRegistrations()
    {
        var compilation = CreateCompilation(
            ("/repo/src/Plain.cs", """
                namespace Demo.Plain;
                public sealed class Foo { public void Scan() { } }
                """));

        Assert.Empty(ExtractAll(compilation));
    }
}
