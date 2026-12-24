using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using System;
using TianWen.Lib.Devices;
using TianWen.Lib.Devices.OpenPHD2;
using TianWen.Lib.Extensions;
using Xunit;

namespace TianWen.Lib.Tests;

[Collection("Guider")]
public class GuiderDeviceTests
{
    [Theory]
    [InlineData("guider://openphd2guiderdevice/localhost/1#Profile", DeviceType.Guider, "localhost/1", "Profile")]
    [InlineData("guider://openphd2guiderdevice/localhost/1/Profile#Display", DeviceType.Guider, "localhost/1/Profile", "Display")]
    public void GivenAnUriDisplayNameDeviceTypeAndClassAreReturned(string uriString, DeviceType expectedType, string expectedId, string expectedDisplayName)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddPHD2();
        serviceCollection.AddDevices();

        var provider = serviceCollection.BuildServiceProvider();
        var registry = provider.GetRequiredService<IDeviceHub>();

        var uri = new Uri(uriString);
        registry.TryGetDeviceFromUri(uri, out var device).ShouldBeTrue();

        device.DeviceClass.ShouldBe(device.GetType().Name, StringCompareShould.IgnoreCase);
        device.DeviceType.ShouldBe(expectedType);
        device.DeviceId.ShouldBe(expectedId);
        device.DisplayName.ShouldBe(expectedDisplayName);
    }

    [Theory]
    [InlineData("guider://OpenPHD2GuiderDevice/127.0.0.1/2/Profile/With/Slash#Slash Profile", 2, "127.0.0.1", "Profile/With/Slash", "Slash Profile")]
    public void GivenGuiderWithSlashInProfileNameWhenParsedThenProfileNameIsCorrect(string uriString, uint instanceId, string host, string profileName, string displayName)
    {
        var device = new OpenPHD2GuiderDevice(new Uri(uriString));
        device.DeviceType.ShouldBe(DeviceType.Guider);
        device.DeviceId.ShouldBe(OpenPHD2GuiderDevice.MakeDeviceId(host, instanceId, profileName));
        device.Host.ShouldBe(host);
        device.ProfileName.ShouldBe(profileName);
        device.DisplayName.ShouldBe(displayName);
    }

    /// <summary>
    /// PHD2 is asked for the profile by its name, so the name has to come out of the address as it went in: "Test Profile" came back as "Test%20Profile".
    /// </summary>
    [Theory]
    [InlineData("Test Profile", "localhost/1/Test%20Profile")]
    [InlineData("Simulator (default)", "localhost/1/Simulator%20(default)")]
    [InlineData("Profile/With/Slash", "localhost/1/Profile/With/Slash")]
    [InlineData("Rig #2", "localhost/1/Rig%20%232")]
    [InlineData("Which one?", "localhost/1/Which%20one%3F")]
    [InlineData("50% crop", "localhost/1/50%25%20crop")]
    [InlineData("100%25", "localhost/1/100%2525")]
    [InlineData("F/4.5 + 0.7x", "localhost/1/F/4.5%20+%200.7x")]
    [InlineData("Übersicht", "localhost/1/%C3%9Cbersicht")]
    public void AProfilesNameComesOutOfTheAddressAsItWentIn(string profileName, string deviceId)
    {
        var phd2 = new OpenPHD2GuiderDevice(DeviceType.Guider, OpenPHD2GuiderDevice.MakeDeviceId("localhost", 1), "PHD2");

        var device = phd2.WithProfile(profileName);

        device.ProfileName.ShouldBe(profileName);
        device.DeviceId.ShouldBe(deviceId);
        new OpenPHD2GuiderDevice(new Uri(device.DeviceUri.ToString())).ProfileName.ShouldBe(profileName, "as read back from a saved profile");
        new OpenPHD2GuiderDevice(new Uri(device.DeviceUri.AbsoluteUri)).ProfileName.ShouldBe(profileName);
    }
}