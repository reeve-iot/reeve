using System.Collections;
using System.Reflection;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using AwesomeAssertions;
using Reeve.Mobile.Core.Navigation;

namespace Reeve.Mobile.Tests;

public sealed class HostTabInitializationTests
{
    private enum Tab
    {
        Home,
        Settings,
    }

    [Fact]
    public void TryInvokeInitialize_NullOrNoInitMember_ReturnsFalse()
    {
        HostTabInitializer.TryInvokeInitialize(null, out _).Should().BeFalse();
        HostTabInitializer.TryInvokeInitialize(new object(), out _).Should().BeFalse();
    }

    [Fact]
    public void TryInvokeInitialize_InitializeAsyncWithCancellationToken_IsInvoked()
    {
        var vm = new CancellationTokenInitVm();

        var invoked = HostTabInitializer.TryInvokeInitialize(vm, out var task);

        invoked.Should().BeTrue();
        vm.Ran.Should().BeTrue();
        task.Should().BeSameAs(vm.ReturnedTask);
    }

    [Fact]
    public void TryInvokeInitialize_ParameterlessInitializeAsync_IsInvoked()
    {
        var vm = new ParameterlessInitVm();

        HostTabInitializer.TryInvokeInitialize(vm, out _).Should().BeTrue();
        vm.Ran.Should().BeTrue();
    }

    [Fact]
    public void TryInvokeInitialize_InitializeCommandExecutable_IsExecuted()
    {
        var vm = new CommandInitVm(canExecute: true);

        HostTabInitializer.TryInvokeInitialize(vm, out _).Should().BeTrue();
        vm.Ran.Should().BeTrue();
    }

    [Fact]
    public void TryInvokeInitialize_InitializeCommandGuardedOff_ReturnsFalseWithoutExecuting()
    {
        var vm = new CommandInitVm(canExecute: false);

        HostTabInitializer.TryInvokeInitialize(vm, out _).Should().BeFalse();
        vm.Ran.Should().BeFalse();
    }

    [Fact]
    public void TryInvokeInitialize_GuardedOffRetry_CachesReflectionAndDoesNotReExecute()
    {
        var vm = new CommandInitVm(canExecute: false);

        HostTabInitializer.TryInvokeInitialize(vm, out _).Should().BeFalse();
        ReflectionCacheContains(vm.GetType()).Should().BeTrue("the first activation must populate the per-Type cache");

        var (commandAfterFirst, initializeAfterFirst) = ReflectionCacheEntry(vm.GetType());
        commandAfterFirst.Should().NotBeNull("the InitializeCommand property lookup is what gets cached");

        for (var i = 0; i < 5; i++)
        {
            HostTabInitializer.TryInvokeInitialize(vm, out _).Should().BeFalse();
            vm.Ran.Should().BeFalse("a guarded-off command is never executed");
            ReflectionCacheContains(vm.GetType()).Should().BeTrue("the cache entry for this type must persist across retries");

            var (commandNow, initializeNow) = ReflectionCacheEntry(vm.GetType());
            commandNow.Should().BeSameAs(commandAfterFirst, "the retry path must reuse the cached PropertyInfo, not re-resolve it");
            initializeNow.Should().BeSameAs(initializeAfterFirst, "the retry path must reuse the cached MethodInfo, not re-resolve it");
        }
    }

    private static IDictionary ReflectionCacheDictionary()
    {
        var field = typeof(HostTabInitializer).GetField(
            "ReflectionCache",
            BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("the per-Type reflection cache backs the fix");
        return (IDictionary)field!.GetValue(null)!;
    }

    private static bool ReflectionCacheContains(Type type) => ReflectionCacheDictionary().Contains(type);

    private static (PropertyInfo? Command, MethodInfo? Initialize) ReflectionCacheEntry(Type type)
    {
        var boxed = ReflectionCacheDictionary()[type];
        boxed.Should().NotBeNull("the cache entry for this type must exist before it can be inspected");

        var tupleType = boxed!.GetType();
        var command = (PropertyInfo?)tupleType.GetField("Item1")!.GetValue(boxed);
        var initialize = (MethodInfo?)tupleType.GetField("Item2")!.GetValue(boxed);
        return (command, initialize);
    }

    [Fact]
    public void Tracker_ResetOnSignOut_ReInitializesTabsOnNextSession()
    {
        var tracker = new HostTabInitializationState<Tab>();

        tracker.NeedsInitialization(Tab.Settings).Should().BeTrue();
        tracker.MarkInitialized(Tab.Settings);
        tracker.NeedsInitialization(Tab.Settings).Should().BeFalse();

        tracker.Reset();

        tracker.NeedsInitialization(Tab.Settings).Should().BeTrue();
        tracker.IsInitialized(Tab.Settings).Should().BeFalse();
    }

    private sealed class CancellationTokenInitVm
    {
        public bool Ran { get; private set; }

        public Task ReturnedTask { get; } = Task.CompletedTask;

        public Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            Ran = true;
            return ReturnedTask;
        }
    }

    private sealed class ParameterlessInitVm
    {
        public bool Ran { get; private set; }

        public Task InitializeAsync()
        {
            Ran = true;
            return Task.CompletedTask;
        }
    }

    private sealed partial class CommandInitVm
    {
        private readonly bool canExecute;

        public CommandInitVm(bool canExecute)
        {
            this.canExecute = canExecute;
            InitializeCommand = new RelayCommand(() => Ran = true, () => this.canExecute);
        }

        public bool Ran { get; private set; }

        public ICommand InitializeCommand { get; }
    }
}
