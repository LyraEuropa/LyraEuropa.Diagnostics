// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.Sample;

public partial class App : Application
{
    public App()
    {
        InitializeComponent();
    }

    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new MainPage()) { Title = "LyraEuropa.Diagnostics sample" };
}
