using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;

namespace LinuxFsExplorer.Core;

/// <summary>
/// Interface language. English is the source language: every string in the code is written in
/// English and used as the lookup key; a missing translation falls back to the English text.
/// Switching language at runtime updates every {l:Tr} binding in XAML immediately.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    public sealed record LanguageInfo(string Code, string NativeName)
    {
        public override string ToString() => NativeName;
    }

    public static IReadOnlyList<LanguageInfo> Languages { get; } = new[]
    {
        new LanguageInfo("en", "English"),
        new LanguageInfo("el", "Ελληνικά"),
    };

    private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> Tables = new()
    {
        ["el"] = StringsGreek.Table,
    };

    private static IReadOnlyDictionary<string, string>? _table;

    public static string Language { get; private set; } = "en";

    /// <summary>Raised after the language changed (code-built text must be refreshed).</summary>
    public static event Action? Changed;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Bumped on every change; XAML bindings listen to it.</summary>
    public int Version { get; private set; }

    public static void SetLanguage(string? code)
    {
        code = code != null && Tables.ContainsKey(code) ? code : "en";
        if (code == Language) return;
        Language = code;
        _table = Tables.GetValueOrDefault(code);
        Instance.Version++;
        Instance.PropertyChanged?.Invoke(Instance, new PropertyChangedEventArgs(nameof(Version)));
        Changed?.Invoke();
    }

    /// <summary>Translate an English UI string.</summary>
    public static string T(string english) =>
        _table != null && _table.TryGetValue(english, out var s) ? s : english;

    /// <summary>Translate an English format string, then fill in {0}, {1}, ...</summary>
    public static string F(string english, params object?[] args) =>
        string.Format(CultureInfo.CurrentCulture, T(english), args);
}

/// <summary>XAML: Text="{l:Tr 'New folder'}" — follows the selected language live.</summary>
[MarkupExtensionReturnType(typeof(object))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding(nameof(Loc.Version))
        {
            Source = Loc.Instance,
            Mode = BindingMode.OneWay,
            Converter = TrConverter.Instance,
            ConverterParameter = Key,
        };
        return binding.ProvideValue(serviceProvider);
    }

    private sealed class TrConverter : IValueConverter
    {
        public static readonly TrConverter Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Loc.T((string)parameter);
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
