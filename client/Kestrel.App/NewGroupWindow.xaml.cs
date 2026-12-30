using System.ComponentModel;
using System.Windows;
using Kestrel.Core.Storage;

namespace Kestrel.App;

public partial class NewGroupWindow : Window
{
    public sealed class MemberOption : INotifyPropertyChanged
    {
        private bool _isChecked;
        public required Contact Contact { get; init; }
        public string Name => Contact.Name;

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value) return;
                _isChecked = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly List<MemberOption> _options;

    public string ResultName { get; private set; } = "";
    public List<Contact> ResultMembers { get; private set; } = new();

    public NewGroupWindow(IReadOnlyList<Contact> contacts)
    {
        InitializeComponent();
        Theme.UseDarkTitleBar(this);
        _options = contacts.Select(c => new MemberOption { Contact = c }).ToList();
        MembersList.ItemsSource = _options;
        if (_options.Count == 0)
        {
            NoContactsText.Visibility = Visibility.Visible;
            CreateGroupButton.IsEnabled = false;
        }
        Loaded += (_, _) => NameBox.Focus();
    }

    private void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        var name = Group.CleanName(NameBox.Text);
        if (name.Length == 0)
        {
            ErrorText.Text = "Write a group name.";
            NameBox.Focus();
            return;
        }
        var selected = _options.Where(o => o.IsChecked).Select(o => o.Contact).ToList();
        if (selected.Count == 0)
        {
            ErrorText.Text = "Choose at least one contact.";
            return;
        }
        if (selected.Count + 1 > Group.MaxMembers)
        {
            ErrorText.Text = $"A group can have up to {Group.MaxMembers} members. Choose fewer contacts.";
            return;
        }
        ResultName = name;
        ResultMembers = selected;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
