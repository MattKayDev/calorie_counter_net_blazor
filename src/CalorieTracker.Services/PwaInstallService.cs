namespace CalorieTracker.Services;

public interface IPwaInstallService
{
    Task<bool> ShouldShowIosInstallBannerAsync();
    Task DismissIosInstallBannerAsync();
    Task<bool> IsIosWebAsync();
    Task<bool> ShouldShowIosCameraTipAsync();
    Task DismissIosCameraTipAsync();
}

public sealed class NoOpPwaInstallService : IPwaInstallService
{
    public Task<bool> ShouldShowIosInstallBannerAsync() => Task.FromResult(false);
    public Task DismissIosInstallBannerAsync() => Task.CompletedTask;
    public Task<bool> IsIosWebAsync() => Task.FromResult(false);
    public Task<bool> ShouldShowIosCameraTipAsync() => Task.FromResult(false);
    public Task DismissIosCameraTipAsync() => Task.CompletedTask;
}
