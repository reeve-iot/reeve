using AwesomeAssertions;
using Microsoft.Maui.Controls;
using Reeve.Mobile.Infrastructure;

namespace Reeve.Mobile.Tests;

public sealed class HostContentBinderTests
{
    private sealed class FakeViewModel
    {
        public string Value { get; set; } = "vm-loaded";
    }

    private static (ContentPage page, Label boundChild) BuildPageWithBoundContent()
    {
        var viewModel = new FakeViewModel();

        var label = new Label();
        label.SetBinding(Label.TextProperty, new Binding(nameof(FakeViewModel.Value)));

        var page = new ContentPage { Content = label };
        page.BindingContext = viewModel;

        return (page, label);
    }

    [Fact]
    public void NaiveReparent_StripsInheritedContext_BindingGoesDead()
    {
        var (page, label) = BuildPageWithBoundContent();
        label.Text.Should().Be("vm-loaded", "the content binds while still under its own page");

        var host = new ContentView();
        host.Content = page.Content;

        label.Text.Should().BeNullOrEmpty("reparenting under a null-context host unbinds the inherited context");
    }

    [Fact]
    public void HostPageContent_PreservesBindingContext_ContentStaysBound()
    {
        var (page, label) = BuildPageWithBoundContent();

        var host = new ContentView();
        HostContentBinder.HostPageContent(host, page);

        host.BindingContext.Should().BeSameAs(page.BindingContext);
        label.Text.Should().Be("vm-loaded", "the container carries the VM so the reparented content stays bound");
    }

    [Fact]
    public void HostPageContent_SwitchingPages_RebindsToNewViewModel()
    {
        var (firstPage, firstLabel) = BuildPageWithBoundContent();
        var (secondPage, secondLabel) = BuildPageWithBoundContent();
        ((FakeViewModel)secondPage.BindingContext).Value = "second-vm";
        secondLabel.SetBinding(Label.TextProperty, new Binding(nameof(FakeViewModel.Value)));

        var host = new ContentView();
        HostContentBinder.HostPageContent(host, firstPage);
        firstLabel.Text.Should().Be("vm-loaded");

        HostContentBinder.HostPageContent(host, secondPage);

        host.BindingContext.Should().BeSameAs(secondPage.BindingContext);
        secondLabel.Text.Should().Be("second-vm");
    }
}
