using BrainstormBuddy.Config;
using Xunit;

namespace BrainstormBuddy.Tests;

public class SettingsViewModelTests
{
    [Fact]
    public void Constructor_DoesNotThrow()
    {
        var config = new AppConfig
        {
            Api = new ApiConfig { BaseUrl = "https://test.example.com/v1", ApiKey = "k", ChatModel = "m", SttModel = "w" }
        };
        var vm = new SettingsViewModel(config);
        Assert.NotNull(vm);
        Assert.NotEmpty(vm.Presets);
        // На Linux AudioDevices будет пустым — это ожидаемо
        Assert.NotNull(vm.AudioDevices);
    }

    [Fact]
    public void DetectPreset_RecognizesGroqUrl()
    {
        var config = new AppConfig
        {
            Api = new ApiConfig { BaseUrl = "https://api.groq.com/openai/v1" }
        };
        var vm = new SettingsViewModel(config);
        Assert.Equal(vm.Presets[0], vm.SelectedPreset);
    }

    // Лимит токенов ответа зажат в 50..32768 (дефолт 25000) — UI не должен
    // уметь сохранить значение ниже 50 или выше 32768 (clamp в сеттере).
    [Theory]
    [InlineData(30, 50)]
    [InlineData(0, 50)]
    [InlineData(-5, 50)]
    [InlineData(50, 50)]
    [InlineData(800, 800)]
    [InlineData(25000, 25000)]
    [InlineData(32768, 32768)]
    [InlineData(99999, 32768)]
    public void MaxResponseTokens_ClampedTo50_32768(int input, int expected)
    {
        var vm = new SettingsViewModel(new AppConfig());
        vm.MaxResponseTokens = input;
        Assert.Equal(expected, vm.MaxResponseTokens);
        Assert.Equal(expected, vm.Config.Advanced.MaxResponseTokens);
    }
}
