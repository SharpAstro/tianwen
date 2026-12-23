using System;
using System.Linq;
using System.Threading.Tasks;
using Shouldly;
using TianWen.Lib.Devices;
using TianWen.Lib.Sequencing;
using TianWen.UI.Abstractions;
using Xunit;

namespace TianWen.Lib.Tests;

[Collection("Encoding")]
public class SessionPersistenceTests(ITestOutputHelper output)
{
    private static Profile CreateTestProfile(int otaCount = 1, Uri? cameraUri = null)
    {
        var otas = new OTAData[otaCount];
        for (var i = 0; i < otaCount; i++)
        {
            otas[i] = new OTAData(
                Name: $"Telescope #{i}",
                FocalLength: 800,
                Camera: cameraUri ?? new Uri($"Camera://FakeDevice/{i + 1}#Fake Camera {i + 1}"),
                Cover: null,
                Focuser: null,
                FilterWheel: null,
                PreferOutwardFocus: null,
                OutwardIsPositive: null,
                Aperture: 100
            );
        }

        return new Profile(Guid.NewGuid(), "Test Profile", new ProfileData(
            Mount: NoneDevice.Instance.DeviceUri,
            Guider: NoneDevice.Instance.DeviceUri,
            OTAs: [.. otas]
        ));
    }

    [Fact]
    public async Task GivenNonDefaultConfigWhenSaveAndLoadThenAllScalarFieldsRestored()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();

        var original = new SessionTabState
        {
            Configuration = new SessionConfiguration(
                SetpointCCDTemperature: new SetpointTemp(-20, SetpointTempKind.Normal),
                CooldownMaxRate: 3.5,
                WarmupMaxRate: 1.5,
                MinHeightAboveHorizon: 25,
                DitherPixel: 3.5,
                SettlePixel: 0.8,
                DitherEveryNthFrame: 7,
                SettleTime: TimeSpan.FromSeconds(15),
                GuidingTries: 5,
                AutoFocusRange: 300,
                AutoFocusStepCount: 11,
                FocusDriftThreshold: 1.15f,
                MaxWaitForRisingTarget: TimeSpan.FromMinutes(30),
                AlwaysRefocusOnNewTarget: true,
                BaselineHfdFrameCount: 5,
                DefaultSubExposure: TimeSpan.FromSeconds(180),
                FocusFilterStrategy: FocusFilterStrategy.UseLuminance,
                MosaicOverlap: 0.3,
                MosaicMargin: 0.15,
                ConditionDeteriorationThreshold: 0.7f,
                ConditionRecoveryTimeout: TimeSpan.FromMinutes(20),
                UnparkMount: false)
        };
        original.InitializeFromProfile(profile, capabilitiesOf: null);

        await SessionPersistence.SaveAsync(original, profile, external, ct);

        // Load into fresh state
        var restored = new SessionTabState();
        var loaded = await SessionPersistence.TryLoadAsync(restored, profile, external, ct);

        loaded.ShouldBeTrue();
        var c = restored.Configuration;
        c.SetpointCCDTemperature.TempC.ShouldBe((sbyte)-20);
        c.CooldownMaxRate.ShouldBe(3.5);
        c.WarmupMaxRate.ShouldBe(1.5);
        c.MinHeightAboveHorizon.ShouldBe((byte)25);
        c.DitherPixel.ShouldBe(3.5);
        c.SettlePixel.ShouldBe(0.8);
        c.DitherEveryNthFrame.ShouldBe(7);
        c.SettleTime.ShouldBe(TimeSpan.FromSeconds(15));
        c.GuidingTries.ShouldBe(5);
        c.AutoFocusRange.ShouldBe(300);
        c.AutoFocusStepCount.ShouldBe(11);
        c.FocusDriftThreshold.ShouldBe(1.15f);
        c.MaxWaitForRisingTarget.ShouldBe(TimeSpan.FromMinutes(30));
        c.AlwaysRefocusOnNewTarget.ShouldBeTrue();
        c.BaselineHfdFrameCount.ShouldBe(5);
        c.DefaultSubExposure.ShouldBe(TimeSpan.FromSeconds(180));
        c.FocusFilterStrategy.ShouldBe(FocusFilterStrategy.UseLuminance);
        c.MosaicOverlap.ShouldBe(0.3);
        c.MosaicMargin.ShouldBe(0.15);
        c.ConditionDeteriorationThreshold.ShouldBe(0.7f);
        c.ConditionRecoveryTimeout.ShouldBe(TimeSpan.FromMinutes(20));
        c.UnparkMount.ShouldBeFalse("Unpark Mount turned off for a small dome must stay off across a restart");
    }

    [Fact]
    public async Task GivenFileSavedBeforeUnparkMountWhenLoadThenItStaysOn()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();

        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        // Rewrite the file as one saved before the setting existed: no UnparkMount field.
        var path = System.IO.Path.Combine(external.AppDataFolder.FullName, "Session", profile.ProfileId.ToString("D") + ".json");
        var json = await System.IO.File.ReadAllTextAsync(path, ct);
        var old = System.Text.RegularExpressions.Regex.Replace(json, @",?\s*""UnparkMount""\s*:\s*(true|false)", "");
        old.ShouldNotBe(json);
        await System.IO.File.WriteAllTextAsync(path, old, ct);

        var restored = new SessionTabState();
        (await SessionPersistence.TryLoadAsync(restored, profile, external, ct)).ShouldBeTrue();
        restored.Configuration.UnparkMount.ShouldBeTrue();
    }

    [Fact]
    public async Task GivenFileSavedWithRampSecondsWhenLoadThenDefaultRatesNeverZero()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();

        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        // Rewrite the file as one saved before #1839: ramp seconds, no rate fields.
        var path = System.IO.Path.Combine(external.AppDataFolder.FullName, "Session", profile.ProfileId.ToString("D") + ".json");
        var json = await System.IO.File.ReadAllTextAsync(path, ct);
        var old = System.Text.RegularExpressions.Regex.Replace(json, @"""(Cooldown|Warmup)MaxRate""\s*:\s*[-0-9.eE+]+", m => $"\"{m.Groups[1].Value}RampSeconds\":300");
        old.ShouldNotBe(json);
        await System.IO.File.WriteAllTextAsync(path, old, ct);

        var restored = new SessionTabState();
        (await SessionPersistence.TryLoadAsync(restored, profile, external, ct)).ShouldBeTrue();
        restored.Configuration.CooldownMaxRate.ShouldBe(CameraCoolingRamp.DefaultCoolingMaxRateCPerMinute);
        restored.Configuration.WarmupMaxRate.ShouldBe(CameraCoolingRamp.DefaultWarmingMaxRateCPerMinute);
    }

    [Fact]
    public async Task GivenPerOtaSetpointWhenSaveAndLoadThenSetpointRestored()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();

        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        state.ChangeCamera(0, static camera => camera with { SetpointTempC = -25, Gain = 200, Offset = 30 });

        await SessionPersistence.SaveAsync(state, profile, external, ct);

        var restored = new SessionTabState();
        var loaded = await SessionPersistence.TryLoadAsync(restored, profile, external, ct);

        loaded.ShouldBeTrue();
        restored.CameraSettings.Length.ShouldBe(1);
        restored.CameraSettings[0].SetpointTempC.ShouldBe((sbyte)-25);
        restored.CameraSettings[0].Gain.ShouldBe(200);
        restored.CameraSettings[0].Offset.ShouldBe(30);
    }

    [Fact]
    public async Task GivenNullProfileWhenTryLoadThenReturnsFalse()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var state = new SessionTabState();

        var loaded = await SessionPersistence.TryLoadAsync(state, null, external, ct);

        loaded.ShouldBeFalse();
    }

    [Fact]
    public async Task GivenNoSavedFileWhenTryLoadThenReturnsFalseButInitializesFromProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile(otaCount: 2);
        var state = new SessionTabState();

        var loaded = await SessionPersistence.TryLoadAsync(state, profile, external, ct);

        loaded.ShouldBeFalse();
        // InitializeFromProfile should still have been called
        state.CameraSettings.Length.ShouldBe(2);
    }

    /// <summary>
    /// A telescope added to the profile starts with the defaults, and the camera that was there keeps what was set for it: its settings are found by
    /// the camera, so another number of telescopes no longer drops them all.
    /// </summary>
    [Fact]
    public async Task GivenATelescopeAddedWhenLoadThenTheCameraThatWasThereKeepsItsSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile1Ota = CreateTestProfile(otaCount: 1);

        // Save with 1 OTA
        var state = new SessionTabState();
        state.InitializeFromProfile(profile1Ota, capabilitiesOf: null);
        state.ChangeCamera(0, static camera => camera with { SetpointTempC = -30 });
        await SessionPersistence.SaveAsync(state, profile1Ota, external, ct);

        // Load with a profile that has 2 OTAs but same profile ID, the new one first
        var profile2Otas = new Profile(profile1Ota.ProfileId, "Test Profile", new ProfileData(
            Mount: NoneDevice.Instance.DeviceUri,
            Guider: NoneDevice.Instance.DeviceUri,
            OTAs: [
                new OTAData("Scope 2", 400, new Uri("Camera://FakeDevice/2#Cam2"), null, null, null, null, null, 60),
                new OTAData("Scope 1", 800, new Uri("Camera://FakeDevice/1#Cam1"), null, null, null, null, null, 100)
            ]
        ));

        var restored = new SessionTabState();
        var loaded = await SessionPersistence.TryLoadAsync(restored, profile2Otas, external, ct);

        loaded.ShouldBeTrue(); // config fields still restored
        restored.CameraSettings.Length.ShouldBe(2);
        restored.CameraSettings[0].SetpointTempC.ShouldBe((sbyte)-10, "the new camera has nothing set");
        restored.CameraSettings[1].SetpointTempC.ShouldBe((sbyte)-30, "the camera that was there, on the second telescope now");
    }

    [Fact]
    public async Task GivenCameraUriChangedWhenLoadThenThatOtaSkipped()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var cameraUri1 = new Uri("Camera://FakeDevice/1#Cam1");
        var profile = CreateTestProfile(cameraUri: cameraUri1);

        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        state.ChangeCamera(0, static camera => camera with { SetpointTempC = -25, Gain = 200 });
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        // Change the camera URI in the profile (same profile ID)
        var cameraUri2 = new Uri("Camera://FakeDevice/2#Cam2");
        var updatedProfile = new Profile(profile.ProfileId, "Test Profile", new ProfileData(
            Mount: NoneDevice.Instance.DeviceUri,
            Guider: NoneDevice.Instance.DeviceUri,
            OTAs: [new OTAData("Telescope #0", 800, cameraUri2, null, null, null, null, null, 100)]
        ));

        var restored = new SessionTabState();
        var loaded = await SessionPersistence.TryLoadAsync(restored, updatedProfile, external, ct);

        loaded.ShouldBeTrue();
        // Setpoint should be the default since camera changed
        restored.CameraSettings[0].SetpointTempC.ShouldBe((sbyte)-10);
        restored.CameraSettings[0].Gain.ShouldBeNull("another camera's gain is not this one's");
    }

    /// <summary>A camera's address also carries what the profile keeps for it: a gain written there is no other camera, and what was set stays set.</summary>
    [Fact]
    public async Task GivenTheAddressOfTheSameCameraEditedWhenLoadThenItsSettingsAreStillThere()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile(cameraUri: new Uri("Camera://FakeDevice/1#Cam1"));
        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        state.ChangeCamera(0, static camera => camera with { SetpointTempC = -25, Gain = 56 });
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        var edited = new Profile(profile.ProfileId, "Test Profile", new ProfileData(
            Mount: NoneDevice.Instance.DeviceUri,
            Guider: NoneDevice.Instance.DeviceUri,
            OTAs: [new OTAData("Telescope #0", 800, new Uri("Camera://FakeDevice/1?gain=139&offset=21#Cam1, renamed"), null, null, null, null, null, 100)]
        ));
        var restored = new SessionTabState();
        (await SessionPersistence.TryLoadAsync(restored, edited, external, ct)).ShouldBeTrue();

        var camera = restored.CameraSettings.ShouldHaveSingleItem();
        ((int)camera.SetpointTempC, camera.Gain, camera.Offset).ShouldBe((-25, 56, null));
    }

    /// <summary>
    /// Every preference the form shows is there again after a restart. Three of them, the meridian flip's, were shown and changed there and never
    /// saved, so each start of the program put them back. Read through the form's own fields, so a new one is covered as it is added.
    /// </summary>
    [Fact]
    public async Task EveryPreferenceOfTheFormSurvivesARestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();
        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);

        var fields = SessionConfigGroups.Groups.SelectMany(static group => group.Fields).ToList();
        // From the last to the first: the earliest flip can only move up once the latest has.
        foreach (var field in Enumerable.Reverse(fields))
        {
            state.Configuration = field.Increment(state.Configuration);
        }
        foreach (var field in fields)
        {
            field.FormatValue(state.Configuration).ShouldNotBe(field.FormatValue(SessionTabState.DefaultConfiguration), $"premise: + changed {field.Label}");
        }

        await SessionPersistence.SaveAsync(state, profile, external, ct);
        var restored = new SessionTabState();
        (await SessionPersistence.TryLoadAsync(restored, profile, external, ct)).ShouldBeTrue();

        foreach (var field in fields)
        {
            field.FormatValue(restored.Configuration).ShouldBe(field.FormatValue(state.Configuration), field.Label);
        }
    }

    /// <summary>
    /// A gain nobody set is nobody's after a restart either, also in a file from before that was told apart: such a file holds the number the tab
    /// started with for every camera, 120 or the profile's, and now that a run changes the camera to what is set here, that would move every rig
    /// off the gain its darks were taken at.
    /// </summary>
    [Theory]
    [InlineData("", 120, 0, null, null)]
    [InlineData("?gain=139&offset=21", 139, 21, null, null)]
    [InlineData("", 100, 30, 100, 30)]
    [InlineData("?gain=139&offset=21", 120, 0, 120, 0)]
    public async Task GivenAFileThatDoesNotSayWhatWasSetWhenLoadThenOnlyWhatDiffersFromTheOldStartIsSet(string query, int savedGain, int savedOffset,
        int? gain, int? offset)
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile(cameraUri: new Uri($"Camera://FakeDevice/1{query}#Cam1"));
        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        state.ChangeCamera(0, camera => camera with { Gain = savedGain, Offset = savedOffset });
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        var path = System.IO.Path.Combine(external.AppDataFolder.FullName, "Session", profile.ProfileId.ToString("D") + ".json");
        var json = await System.IO.File.ReadAllTextAsync(path, ct);
        var old = System.Text.RegularExpressions.Regex.Replace(json, @",?\s*""OnlyWhatWasSet""\s*:\s*true", "");
        old.ShouldNotBe(json);
        await System.IO.File.WriteAllTextAsync(path, old, ct);

        var restored = new SessionTabState();
        (await SessionPersistence.TryLoadAsync(restored, profile, external, ct)).ShouldBeTrue();

        (restored.CameraSettings[0].Gain, restored.CameraSettings[0].Offset).ShouldBe((gain, offset));
    }

    /// <summary>Set to the very number the tab used to start with, it is set; and what nobody set stays so.</summary>
    [Theory]
    [InlineData(120, 0)]
    [InlineData(null, null)]
    public async Task GivenAGainSetOrNotWhenSaveAndLoadThenItIsTheSame(int? gain, int? offset)
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();
        var state = new SessionTabState();
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        state.ChangeCamera(0, camera => camera with { Gain = gain, Offset = offset });
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        var restored = new SessionTabState();
        (await SessionPersistence.TryLoadAsync(restored, profile, external, ct)).ShouldBeTrue();

        (restored.CameraSettings[0].Gain, restored.CameraSettings[0].Offset).ShouldBe((gain, offset));
    }

    [Fact]
    public async Task GivenNullableTimeSpanFieldsNullWhenRoundTripThenRemainNull()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();

        var state = new SessionTabState
        {
            Configuration = SessionTabState.DefaultConfiguration with
            {
                MaxWaitForRisingTarget = null,
                DefaultSubExposure = null,
                ConditionRecoveryTimeout = null
            }
        };
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        var restored = new SessionTabState();
        var loaded = await SessionPersistence.TryLoadAsync(restored, profile, external, ct);

        loaded.ShouldBeTrue();
        restored.Configuration.MaxWaitForRisingTarget.ShouldBeNull();
        restored.Configuration.DefaultSubExposure.ShouldBeNull();
        restored.Configuration.ConditionRecoveryTimeout.ShouldBeNull();
    }

    [Fact]
    public async Task GivenSiteLatLonWhenSaveAndLoadThenNotPersisted()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = new FakeExternal(output);
        var profile = CreateTestProfile();

        var state = new SessionTabState
        {
            Configuration = SessionTabState.DefaultConfiguration with
            {
                SiteLatitude = 48.2,
                SiteLongitude = 16.3
            }
        };
        state.InitializeFromProfile(profile, capabilitiesOf: null);
        await SessionPersistence.SaveAsync(state, profile, external, ct);

        var restored = new SessionTabState();
        await SessionPersistence.TryLoadAsync(restored, profile, external, ct);

        // Site coordinates are injected at start time, not persisted
        double.IsNaN(restored.Configuration.SiteLatitude).ShouldBeTrue();
        double.IsNaN(restored.Configuration.SiteLongitude).ShouldBeTrue();
    }
}
