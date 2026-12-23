using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;

namespace Beacon;

// Dark, rounded look for the shared settings menu, matching the queue window.
// Everything hangs off the menu's own Resources, so submenus and items added
// later (Sources, a custom Size) pick it up without being styled one by one.
public static class MenuTheme
{
    public static void Apply(ContextMenu menu)
    {
        var dict = (ResourceDictionary)XamlReader.Parse(Xaml);
        menu.Resources = dict;
        menu.Style = (Style)dict["BeaconMenu"];
    }

    // The same look for hover tips.
    public static ToolTip Tip(object content) => new()
    {
        Style = (Style)XamlReader.Parse(TipXaml),
        Content = content is string s ? new TextBlock { Text = s, TextWrapping = TextWrapping.Wrap } : content,
    };

    private const string TipXaml = """
        <Style TargetType="ToolTip" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Setter Property="OverridesDefaultStyle" Value="True" />
          <Setter Property="HasDropShadow" Value="False" />
          <Setter Property="FontFamily" Value="Segoe UI, Microsoft YaHei UI" />
          <Setter Property="FontSize" Value="12" />
          <Setter Property="Foreground" Value="#E8EAED" />
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ToolTip">
                <Border Background="#18191D" BorderBrush="#33383F" BorderThickness="1" CornerRadius="8" Padding="10,7" MaxWidth="340">
                  <ContentPresenter />
                </Border>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """;

    private const string Xaml = """
        <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <SolidColorBrush x:Key="Panel" Color="#18191D" />
          <SolidColorBrush x:Key="Edge" Color="#33383F" />
          <SolidColorBrush x:Key="Hover" Color="#2B2E35" />
          <SolidColorBrush x:Key="Ink" Color="#E8EAED" />
          <SolidColorBrush x:Key="Dim" Color="#9AA0A8" />

          <Style x:Key="BeaconMenu" TargetType="ContextMenu">
            <Setter Property="OverridesDefaultStyle" Value="True" />
            <Setter Property="HasDropShadow" Value="False" />
            <Setter Property="FontFamily" Value="Segoe UI, Microsoft YaHei UI" />
            <Setter Property="FontSize" Value="13" />
            <Setter Property="Foreground" Value="{StaticResource Ink}" />
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="ContextMenu">
                  <Border Background="{StaticResource Panel}" BorderBrush="{StaticResource Edge}" BorderThickness="1"
                          CornerRadius="10" Padding="5" MinWidth="180">
                    <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle" />
                  </Border>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>

          <Style x:Key="{x:Static MenuItem.SeparatorStyleKey}" TargetType="Separator">
            <Setter Property="OverridesDefaultStyle" Value="True" />
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="Separator">
                  <Border Height="1" Margin="10,5" Background="{StaticResource Edge}" />
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>

          <Style TargetType="MenuItem">
            <Setter Property="OverridesDefaultStyle" Value="True" />
            <Setter Property="Foreground" Value="{StaticResource Ink}" />
            <Setter Property="Template">
              <Setter.Value>
                <ControlTemplate TargetType="MenuItem">
                  <Grid>
                    <Border x:Name="Row" CornerRadius="6" Background="Transparent" Padding="10,6">
                      <Grid>
                        <Grid.ColumnDefinitions>
                          <ColumnDefinition Width="20" />
                          <ColumnDefinition Width="*" />
                          <ColumnDefinition Width="Auto" />
                        </Grid.ColumnDefinitions>
                        <Path x:Name="Check" Data="M 0 4 L 3.5 7.5 L 10 0.5" Stroke="#2ECC71" StrokeThickness="1.8"
                              StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
                              HorizontalAlignment="Left" VerticalAlignment="Center" Visibility="Hidden" />
                        <ContentPresenter Grid.Column="1" ContentSource="Header" RecognizesAccessKey="True" VerticalAlignment="Center" />
                        <Path x:Name="Arrow" Grid.Column="2" Data="M 0 0 L 4 4 L 0 8" Stroke="{StaticResource Dim}" StrokeThickness="1.5"
                              StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
                              Margin="24,0,0,0" VerticalAlignment="Center" Visibility="Collapsed" />
                      </Grid>
                    </Border>
                    <Popup x:Name="PART_Popup" Placement="Right" HorizontalOffset="6" VerticalOffset="-6" AllowsTransparency="True"
                           Focusable="False" PopupAnimation="Fade"
                           IsOpen="{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}">
                      <Border Background="{StaticResource Panel}" BorderBrush="{StaticResource Edge}" BorderThickness="1"
                              CornerRadius="10" Padding="5" MinWidth="150">
                        <ItemsPresenter KeyboardNavigation.DirectionalNavigation="Cycle" />
                      </Border>
                    </Popup>
                  </Grid>
                  <ControlTemplate.Triggers>
                    <Trigger Property="HasItems" Value="True">
                      <Setter TargetName="Arrow" Property="Visibility" Value="Visible" />
                    </Trigger>
                    <Trigger Property="IsChecked" Value="True">
                      <Setter TargetName="Check" Property="Visibility" Value="Visible" />
                    </Trigger>
                    <Trigger Property="IsHighlighted" Value="True">
                      <Setter TargetName="Row" Property="Background" Value="{StaticResource Hover}" />
                    </Trigger>
                    <Trigger Property="IsEnabled" Value="False">
                      <Setter Property="Foreground" Value="{StaticResource Dim}" />
                    </Trigger>
                  </ControlTemplate.Triggers>
                </ControlTemplate>
              </Setter.Value>
            </Setter>
          </Style>
        </ResourceDictionary>
        """;
}
