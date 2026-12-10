using Castle.MicroKernel;
using Castle.MicroKernel.Registration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using ServiceDescriptor = Microsoft.Extensions.DependencyInjection.ServiceDescriptor;

namespace Castle.Windsor.Extensions.DependencyInjection.Tests
{
	/// <summary>
	/// Bug 20237: a scope must not hold a scope wide lock while it constructs an instance.
	/// Registrations read the static <see cref="WindsorDependencyInjectionOptions"/>, hence the collection.
	/// </summary>
	[Collection(nameof(DoNotParallelize))]
	public class ScopedInstanceConcurrencyTests : IDisposable
	{
		private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
		private const int ThreadCount = 32;

		private WindsorContainer container;
		private WindsorServiceProviderFactory factory;
		private IServiceProvider serviceProvider;

		public ScopedInstanceConcurrencyTests()
		{
			WindsorDependencyInjectionOptions.MapNetStaticToSingleton = false;
		}

		public void Dispose()
		{
			(serviceProvider as IDisposable)?.Dispose();
			factory?.Dispose();
			container?.Dispose();
		}

		[Fact]
		public void Root_scoped_service_and_windsor_singleton_built_on_two_threads_do_not_deadlock()
		{
			var sp = BuildServiceProvider(
				services =>
				{
					services.AddSingleton<RootScopedLeaf>();
					services.AddSingleton<RootScopedNeedingWindsorSingleton>();
				},
				Component.For<InversionGate>().Instance(new InversionGate()),
				Component.For<WindsorSingletonNeedingRootScoped>().LifestyleSingleton());

			var request = OnDedicatedThread(() => sp.GetRequiredService<RootScopedNeedingWindsorSingleton>());
			var startup = OnDedicatedThread(() => container.Resolve<WindsorSingletonNeedingRootScoped>());

			AssertCompleted(request, startup);
			Assert.Same(startup.Result, request.Result.WindsorSingleton);
			Assert.Same(sp.GetRequiredService<RootScopedLeaf>(), startup.Result.Leaf);
		}

		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public void Component_under_construction_does_not_block_other_components_of_the_same_scope(bool otherAlreadyCached)
		{
			var gate = new ConstructionGate();
			var sp = BuildServiceProvider(
				services =>
				{
					services.AddSingleton<BlockedInConstructor>();
					services.AddSingleton<RootScopedLeaf>();
				},
				Component.For<ConstructionGate>().Instance(gate));
			if (otherAlreadyCached)
			{
				sp.GetRequiredService<RootScopedLeaf>();
			}

			var blocked = OnDedicatedThread(() => sp.GetRequiredService<BlockedInConstructor>());
			Assert.True(gate.Entered.Wait(Timeout));
			var other = OnDedicatedThread(() => sp.GetRequiredService<RootScopedLeaf>());
			try
			{
				AssertCompleted(other);
			}
			finally
			{
				gate.Release.Set();
			}
			AssertCompleted(blocked);
		}

		[Theory]
		[InlineData(ServiceLifetime.Singleton)]
		[InlineData(ServiceLifetime.Scoped)]
		public void Concurrent_resolutions_of_the_same_component_construct_it_once(ServiceLifetime lifetime)
		{
			var counter = new ConstructionCounter();
			var sp = BuildServiceProvider(
				services => services.Add(new ServiceDescriptor(typeof(SlowCountedService), typeof(SlowCountedService), lifetime)),
				Component.For<ConstructionCounter>().Instance(counter));

			using (var scope = sp.CreateScope())
			using (var barrier = new Barrier(ThreadCount))
			{
				var scopedProvider = scope.ServiceProvider;
				var resolutions = Enumerable.Range(0, ThreadCount)
					.Select(_ => OnDedicatedThread(() =>
					{
						barrier.SignalAndWait(Timeout);
						return scopedProvider.GetRequiredService<SlowCountedService>();
					}))
					.ToArray();

				AssertCompleted(resolutions);
				Assert.Equal(1, counter.Count);
				Assert.Single(resolutions.Select(r => r.Result).Distinct());
			}
		}

		[Fact]
		public void Component_under_construction_can_resolve_same_scope_components_on_the_same_thread()
		{
			var sp = BuildServiceProvider(services =>
			{
				services.AddSingleton<RootScopedLeaf>();
				services.AddSingleton<ResolvesLeafInConstructor>();
			});

			var outer = OnDedicatedThread(() => sp.GetRequiredService<ResolvesLeafInConstructor>());

			AssertCompleted(outer);
			Assert.Same(sp.GetRequiredService<RootScopedLeaf>(), outer.Result.Leaf);
		}

		[Fact]
		public void Component_resolving_itself_during_construction_fails_instead_of_hanging()
		{
			var sp = BuildServiceProvider(services => services.AddSingleton<ResolvesItselfInConstructor>());

			var resolution = OnDedicatedThread(() => Catches.Exception(() => sp.GetRequiredService<ResolvesItselfInConstructor>()));

			AssertCompleted(resolution);
			Assert.Contains(InnerExceptions(resolution.Result), e => e is CircularDependencyException);
		}

		[Fact]
		public void Failed_construction_is_retried_by_the_next_resolution()
		{
			var plan = new FailurePlan { FailuresLeft = 1 };
			var sp = BuildServiceProvider(
				services => services.AddSingleton<FailsWhilePlanned>(),
				Component.For<FailurePlan>().Instance(plan),
				Component.For<ConstructionGate>().Instance(new ConstructionGate(released: true)));

			var failure = Catches.Exception(() => sp.GetRequiredService<FailsWhilePlanned>());
			var retried = sp.GetRequiredService<FailsWhilePlanned>();

			Assert.Contains(InnerExceptions(failure), e => e is PlannedFailureException);
			Assert.Same(retried, sp.GetRequiredService<FailsWhilePlanned>());
			Assert.Equal(2, plan.Attempts);
		}

		[Fact]
		public void Thread_waiting_for_a_construction_that_fails_does_not_hang_and_retries()
		{
			var plan = new FailurePlan { FailuresLeft = 1 };
			var gate = new ConstructionGate();
			var sp = BuildServiceProvider(
				services => services.AddSingleton<FailsWhilePlanned>(),
				Component.For<FailurePlan>().Instance(plan),
				Component.For<ConstructionGate>().Instance(gate));

			var failing = OnDedicatedThread(() => Catches.Exception(() => sp.GetRequiredService<FailsWhilePlanned>()));
			Assert.True(gate.Entered.Wait(Timeout));
			FailsWhilePlanned resolvedByWaiter = null;
			var waiter = new Thread(() => resolvedByWaiter = sp.GetRequiredService<FailsWhilePlanned>()) { IsBackground = true };
			waiter.Start();
			SpinWait.SpinUntil(() => (waiter.ThreadState & ThreadState.WaitSleepJoin) != 0, Timeout);
			gate.Release.Set();

			AssertCompleted(failing);
			Assert.True(waiter.Join(Timeout), "The waiting thread was not released by the failed construction.");
			Assert.Contains(InnerExceptions(failing.Result), e => e is PlannedFailureException);
			Assert.NotNull(resolvedByWaiter);
			Assert.Same(resolvedByWaiter, sp.GetRequiredService<FailsWhilePlanned>());
			Assert.Equal(2, plan.Attempts);
		}

		[Fact]
		public void Transient_instances_are_released_when_their_scope_is_disposed()
		{
			var sp = BuildServiceProvider(services => services.AddTransient<DisposableService>());
			var fromRoot = sp.GetRequiredService<DisposableService>();
			DisposableService[] fromScope;

			using (var scope = sp.CreateScope())
			using (var barrier = new Barrier(ThreadCount))
			{
				var scopedProvider = scope.ServiceProvider;
				var resolutions = Enumerable.Range(0, ThreadCount)
					.Select(_ => OnDedicatedThread(() =>
					{
						barrier.SignalAndWait(Timeout);
						return Enumerable.Range(0, 50).Select(__ => scopedProvider.GetRequiredService<DisposableService>()).ToArray();
					}))
					.ToArray();
				AssertCompleted(resolutions);
				fromScope = resolutions.SelectMany(r => r.Result).ToArray();

				Assert.Equal(ThreadCount * 50, fromScope.Distinct().Count());
				Assert.DoesNotContain(fromScope, s => s.Disposed);
			}

			Assert.All(fromScope, s => Assert.True(s.Disposed));
			Assert.False(fromRoot.Disposed);
			(sp as IDisposable).Dispose();
			Assert.True(fromRoot.Disposed);
		}

		[Fact]
		public void Scoped_instances_are_released_in_reverse_order_of_creation_when_their_scope_is_disposed()
		{
			var sp = BuildServiceProvider(services =>
			{
				services.AddSingleton<DisposalLog>();
				services.AddScoped<DisposableService>();
				services.AddScoped<DisposableDependent>();
			});
			var log = sp.GetRequiredService<DisposalLog>();
			DisposableDependent dependent;

			using (var scope = sp.CreateScope())
			{
				dependent = scope.ServiceProvider.GetRequiredService<DisposableDependent>();
			}

			Assert.Equal(new object[] { dependent, dependent.Dependency }, log.Disposed);
		}

		[Theory]
		[InlineData(ServiceLifetime.Scoped)]
		[InlineData(ServiceLifetime.Transient)]
		public void Resolving_from_a_disposed_scope_throws(ServiceLifetime lifetime)
		{
			var sp = BuildServiceProvider(
				services => services.Add(new ServiceDescriptor(typeof(RootScopedLeaf), typeof(RootScopedLeaf), lifetime)));
			var scope = sp.CreateScope();
			var scopedProvider = scope.ServiceProvider;
			scopedProvider.GetRequiredService<RootScopedLeaf>();
			scope.Dispose();

			Assert.Throws<ObjectDisposedException>(() => scopedProvider.GetRequiredService<RootScopedLeaf>());
		}

		[Fact]
		public void Instance_constructed_while_its_scope_is_disposed_is_released_and_not_handed_out()
		{
			var gate = new ConstructionGate();
			var sp = BuildServiceProvider(
				services => services.AddScoped<BlockedInConstructor>(),
				Component.For<ConstructionGate>().Instance(gate));
			var scope = sp.CreateScope();
			var scopedProvider = scope.ServiceProvider;

			var resolution = OnDedicatedThread(() => Catches.Exception(() => scopedProvider.GetRequiredService<BlockedInConstructor>()));
			Assert.True(gate.Entered.Wait(Timeout));
			scope.Dispose();
			gate.Release.Set();

			AssertCompleted(resolution);
			Assert.IsType<ObjectDisposedException>(resolution.Result);
			Assert.True(gate.Constructing.Disposed);
		}

		private IServiceProvider BuildServiceProvider(Action<IServiceCollection> configure, params IRegistration[] windsorRegistrations)
		{
			container = new WindsorContainer();
			factory = new WindsorServiceProviderFactory(container);
			var services = new ServiceCollection();
			configure(services);
			factory.CreateBuilder(services);
			container.Register(windsorRegistrations);
			return serviceProvider = factory.CreateServiceProvider(container);
		}

		private static Task<T> OnDedicatedThread<T>(Func<T> resolve)
		{
			return Task.Factory.StartNew(resolve, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
		}

		private static void AssertCompleted(params Task[] resolutions)
		{
			Assert.True(Task.WaitAll(resolutions, Timeout), "Resolution did not complete in time: threads are deadlocked or blocked.");
		}

		private static IEnumerable<Exception> InnerExceptions(Exception exception)
		{
			for (var current = exception; current != null; current = current.InnerException)
			{
				yield return current;
			}
		}

		public sealed class RootScopedLeaf
		{
		}

		public sealed class InversionGate
		{
			public ManualResetEventSlim RootScopedConstructionStarted { get; } = new ManualResetEventSlim();

			public ManualResetEventSlim WindsorSingletonConstructionStarted { get; } = new ManualResetEventSlim();
		}

		public sealed class RootScopedNeedingWindsorSingleton
		{
			public RootScopedNeedingWindsorSingleton(InversionGate gate, IWindsorContainer container)
			{
				gate.RootScopedConstructionStarted.Set();
				gate.WindsorSingletonConstructionStarted.Wait(Timeout);
				WindsorSingleton = container.Resolve<WindsorSingletonNeedingRootScoped>();
			}

			public WindsorSingletonNeedingRootScoped WindsorSingleton { get; }
		}

		public sealed class WindsorSingletonNeedingRootScoped
		{
			public WindsorSingletonNeedingRootScoped(InversionGate gate, IWindsorContainer container)
			{
				gate.WindsorSingletonConstructionStarted.Set();
				gate.RootScopedConstructionStarted.Wait(Timeout);
				Leaf = container.Resolve<RootScopedLeaf>();
			}

			public RootScopedLeaf Leaf { get; }
		}

		public sealed class ConstructionGate
		{
			public ConstructionGate(bool released = false)
			{
				Release = new ManualResetEventSlim(released);
			}

			public ManualResetEventSlim Entered { get; } = new ManualResetEventSlim();

			public ManualResetEventSlim Release { get; }

			public BlockedInConstructor Constructing { get; set; }
		}

		public sealed class BlockedInConstructor : IDisposable
		{
			public BlockedInConstructor(ConstructionGate gate)
			{
				gate.Constructing = this;
				gate.Entered.Set();
				gate.Release.Wait(Timeout);
			}

			public bool Disposed { get; private set; }

			public void Dispose()
			{
				Disposed = true;
			}
		}

		public sealed class ConstructionCounter
		{
			private int count;

			public int Count => count;

			public void Increment() => Interlocked.Increment(ref count);
		}

		public sealed class SlowCountedService
		{
			public SlowCountedService(ConstructionCounter counter)
			{
				counter.Increment();
				Thread.Sleep(50);
			}
		}

		public sealed class ResolvesLeafInConstructor
		{
			public ResolvesLeafInConstructor(IServiceProvider serviceProvider)
			{
				Leaf = serviceProvider.GetRequiredService<RootScopedLeaf>();
			}

			public RootScopedLeaf Leaf { get; }
		}

		public sealed class ResolvesItselfInConstructor
		{
			public ResolvesItselfInConstructor(IServiceProvider serviceProvider)
			{
				serviceProvider.GetRequiredService<ResolvesItselfInConstructor>();
			}
		}

		public sealed class PlannedFailureException : Exception
		{
		}

		public sealed class FailurePlan
		{
			public int FailuresLeft;
			public int Attempts;
		}

		public sealed class FailsWhilePlanned
		{
			public FailsWhilePlanned(FailurePlan plan, ConstructionGate gate)
			{
				Interlocked.Increment(ref plan.Attempts);
				gate.Entered.Set();
				gate.Release.Wait(Timeout);
				if (Interlocked.Decrement(ref plan.FailuresLeft) >= 0)
				{
					throw new PlannedFailureException();
				}
			}
		}

		public sealed class DisposalLog
		{
			public List<object> Disposed { get; } = new List<object>();
		}

		public class DisposableService : IDisposable
		{
			private readonly DisposalLog log;

			public DisposableService(DisposalLog log = null)
			{
				this.log = log;
			}

			public bool Disposed { get; private set; }

			public void Dispose()
			{
				Disposed = true;
				log?.Disposed.Add(this);
			}
		}

		public sealed class DisposableDependent : IDisposable
		{
			private readonly DisposalLog log;

			public DisposableDependent(DisposableService dependency, DisposalLog log)
			{
				Dependency = dependency;
				this.log = log;
			}

			public DisposableService Dependency { get; }

			public void Dispose()
			{
				log.Disposed.Add(this);
			}
		}
	}
}
