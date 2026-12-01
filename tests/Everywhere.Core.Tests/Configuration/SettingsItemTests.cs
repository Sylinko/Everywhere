using Everywhere.Configuration;

namespace Everywhere.Core.Tests.Configuration;

public sealed class SettingsItemTests
{
    [Test, SetCulture("de-DE")]
    public void ValueText_WhenEditingDouble_UsesLocalNumberFormat()
    {
        var item = new SettingsDoubleItem { MaxValue = 2000, Step = 0.1 };

        item.ValueText = "1.234,5";

        Assert.That(item.Value, Is.EqualTo(1234.5));
        Assert.That(item.ValueText, Is.EqualTo("1234,5"));
    }

    [Test]
    public void IsExpandable_DoesNotOverrideExplicitCollapsedState()
    {
        var item = new EmptySettingsTemplatedItem
        {
            IsExpanded = false
        };

        item.IsExpandable = true;

        Assert.That(item.IsExpanded, Is.False);
    }

    [Test]
    public void IsExpandable_WhenDisabledCollapsesItem()
    {
        var item = new EmptySettingsTemplatedItem
        {
            IsExpanded = true
        };

        item.IsExpandable = true;
        item.IsExpandable = false;

        Assert.That(item.IsExpanded, Is.False);
    }
}
