using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace AvaCodeStats.Controls;

/// <summary>Finds controls inside a page.</summary>
internal static class VisualTree
{
    /// <summary>Everything of one type below <paramref name="root"/>, from the top of the page down.</summary>
    public static IEnumerable<T> Descendants<T>(this DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) yield return found;
            foreach (var deeper in child.Descendants<T>()) yield return deeper;
        }
    }

    /// <summary>Puts the keyboard on a quota's row (see ClickableRow in Styles.xaml). False when there is no such row.</summary>
    public static bool FocusRow(this DependencyObject root, string key) =>
        root.Descendants<Button>().FirstOrDefault(b => AutomationProperties.GetAutomationId(b) == key)?.Focus() == true;
}
