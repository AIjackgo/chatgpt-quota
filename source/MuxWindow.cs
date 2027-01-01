using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ChatGPTQuota
{
    // Small editor for the third-party models that the embedded codex-mux gateway exposes to Codex.
    sealed class MuxWindow : Window
    {
        readonly ListBox list = new ListBox();
        readonly TextBox name = new TextBox();
        readonly TextBox slug = new TextBox();
        readonly TextBox baseUrl = new TextBox();
        readonly TextBox apiKey = new TextBox();
        readonly TextBox headers = new TextBox();
        readonly TextBox priority = new TextBox();
        readonly ComboBox wire = new ComboBox();
        readonly TextBlock hint = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DimGray };
        readonly List<MuxModel> models = new List<MuxModel>();
        MuxModel current;
        bool loading;

        public MuxWindow()
        {
            Title = "Codex 多模型 · 模型配置";
            Width = 780;
            Height = 560;
            MinWidth = 680;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
            FontSize = 13;
            Content = BuildContent();
            WireList();
            models = MuxFiles.LoadModels();
            RefreshList(models.Count > 0 ? 0 : -1);
            if (models.Count == 0)
                hint.Text = "还没有模型：点「新增」填写模型 ID、上游地址（Base URL）和 API Key。";
        }

        TextBlock Label(string text)
        {
            return new TextBlock { Text = text, Margin = new Thickness(0, 8, 0, 3), Foreground = Brushes.DimGray };
        }

        UIElement BuildContent()
        {
            var root = new Grid { Margin = new Thickness(14) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var listArea = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
            var listButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var add = new Button { Content = "新增", Width = 64, Margin = new Thickness(0, 0, 6, 0) };
            var remove = new Button { Content = "删除", Width = 64 };
            add.Click += delegate { Commit(); models.Add(new MuxModel { Slug = "new-model", Name = "新模型", BaseUrl = "https://", Wire = "responses" }); RefreshList(models.Count - 1); };
            remove.Click += delegate {
                if (current == null) return;
                models.Remove(current);
                MuxFiles.SaveModels(models);
                RefreshList(models.Count > 0 ? 0 : -1);
                hint.Text = "已删除。";
            };
            listButtons.Children.Add(add);
            listButtons.Children.Add(remove);
            DockPanel.SetDock(listButtons, Dock.Bottom);
            listArea.Children.Add(listButtons);
            listArea.Children.Add(list);
            Grid.SetRow(listArea, 0);
            Grid.SetColumn(listArea, 0);
            root.Children.Add(listArea);

            var form = new StackPanel();
            wire.ItemsSource = new[] { "responses", "chat" };
            headers.AcceptsReturn = true;
            headers.TextWrapping = TextWrapping.Wrap;
            headers.Height = 72;
            headers.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            form.Children.Add(Label("显示名称（在 Codex 模型下拉里显示）"));
            form.Children.Add(name);
            form.Children.Add(Label("模型 ID / slug（请求体里的 model，必须与上游一致）"));
            form.Children.Add(slug);
            form.Children.Add(Label("上游地址 Base URL（不含 /responses 或 /chat/completions）"));
            form.Children.Add(baseUrl);
            form.Children.Add(Label("API Key（作为 Authorization: Bearer 发送，可留空）"));
            form.Children.Add(apiKey);
            form.Children.Add(Label("协议"));
            form.Children.Add(wire);
            form.Children.Add(Label("额外请求头（每行一个 Name: value，可留空）"));
            form.Children.Add(headers);
            form.Children.Add(Label("排序（priority，越小越靠前；留空按 2）"));
            form.Children.Add(priority);
            Grid.SetRow(form, 0);
            Grid.SetColumn(form, 1);
            root.Children.Add(form);

            var bottom = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var save = new Button { Content = "保存", Width = 76, Margin = new Thickness(0, 0, 8, 0) };
            var close = new Button { Content = "关闭", Width = 76 };
            save.Click += delegate { Commit(); MuxFiles.SaveModels(models); hint.Text = "已保存，网关立即生效（已启用的 Codex 新会话即可选）。"; };
            close.Click += delegate { Close(); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(save);
            buttons.Children.Add(close);
            Grid.SetColumn(hint, 0);
            Grid.SetColumn(buttons, 1);
            bottom.Children.Add(hint);
            bottom.Children.Add(buttons);
            Grid.SetRow(bottom, 1);
            Grid.SetColumnSpan(bottom, 2);
            root.Children.Add(bottom);
            return root;
        }

        void Commit()
        {
            if (loading || current == null) return;
            current.Name = name.Text.Trim();
            current.Slug = slug.Text.Trim();
            current.BaseUrl = baseUrl.Text.Trim();
            current.ApiKey = apiKey.Text.Trim();
            current.Headers = headers.Text ?? "";
            current.Wire = Convert.ToString(wire.SelectedItem) ?? "responses";
            int parsed;
            current.Priority = Int32.TryParse(priority.Text.Trim(), out parsed) && parsed >= 0 ? parsed : 2;
        }

        void RefreshList(int selectIndex)
        {
            loading = true;
            list.ItemsSource = models.Select(m => (String.IsNullOrEmpty(m.Name) ? m.Slug : m.Name) + "  ·  " + m.Slug).ToList();
            list.SelectedIndex = selectIndex;
            loading = false;
            current = selectIndex >= 0 && selectIndex < models.Count ? models[selectIndex] : null;
            ShowCurrent();
        }

        void ShowCurrent()
        {
            loading = true;
            if (current == null)
            {
                name.Text = slug.Text = baseUrl.Text = apiKey.Text = headers.Text = priority.Text = "";
                wire.SelectedIndex = 0;
            }
            else
            {
                name.Text = current.Name ?? "";
                slug.Text = current.Slug ?? "";
                baseUrl.Text = current.BaseUrl ?? "";
                apiKey.Text = current.ApiKey ?? "";
                headers.Text = current.Headers ?? "";
                priority.Text = current.Priority.ToString();
                wire.SelectedItem = String.Equals(current.Wire, "chat", StringComparison.OrdinalIgnoreCase) ? "chat" : "responses";
            }
            loading = false;
        }

        void WireList()
        {
            list.SelectionChanged += delegate {
                if (loading) return;
                Commit();
                current = list.SelectedIndex >= 0 && list.SelectedIndex < models.Count ? models[list.SelectedIndex] : null;
                ShowCurrent();
            };
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            Commit();
            MuxFiles.SaveModels(models);
            base.OnClosing(e);
        }
    }
}
