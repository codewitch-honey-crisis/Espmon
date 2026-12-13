# HWKit provider plugins

A provider plugin is a HWKit provider in a DLL of its own. It's written like any other
provider and published with Native AOT, so it's a plain native DLL that carries its own copy
of the .NET runtime. A host loads it with `NativeProvider.Load(path)` and gets back an
ordinary `IHardwareInfoProvider`.

Everything is in the `HWKit.Plugins` namespace:

| | |
|---|---|
| `ProviderAbi.cs` | The C ABI: the two function tables, the version, and `hwkit_provider_create` |
| `ProviderExport` | Plugin side: exposes any `IHardwareInfoProvider` through the ABI |
| `NativeProvider` | Host side: loads a plugin DLL and wraps it as an `IHardwareInfoProvider` |

## Writing a plugin

1. Make a class library that references HWKit, and set it up to publish as a Native AOT
   shared library (see `samples/SampleProvider/SampleProvider.csproj`):

   ```xml
   <RuntimeIdentifier>win-x64</RuntimeIdentifier>
   <PublishAot>true</PublishAot>
   <NativeLib>Shared</NativeLib>
   <SelfContained>true</SelfContained>
   <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
   ```

2. Write the provider as usual. Subclass `HardwareInfoProviderBase`, publish values with
   `Publish(path, unit, getter)` and take them back with `Revoke(path)`. Override
   `GetIdentifier()` with a short name made of letters, such as `mygpu`. Your values then
   appear as `/mygpu/...`.

3. Export the one function hosts look for. It must be in your own project, because Native
   AOT only exports methods from the project being published:

   ```csharp
   public static unsafe class Exports
   {
       [UnmanagedCallersOnly(EntryPoint = ProviderAbi.CreateEntryPoint)]
       public static int Create(ProviderHostApi* host, ProviderApi* provider)
           => ProviderExport.Create(host, provider, () => new MyProvider());
   }
   ```

4. Run `dotnet publish -c Release`. The plugin is the `.dll` in the `publish` folder.

## Loading one

```csharp
var provider = NativeProvider.Load(@"C:\path\to\MyProvider.dll");
collection.Providers.Add(provider);
provider.Start();
```

`Load` only loads. It doesn't decide which files are safe to load. A plugin runs with the
host's rights, so a host that runs elevated should check where a file came from first.
Espmon does this for its service (see below).

The DLL's own dependencies are searched for only next to it and in System32, never in the
current directory or on PATH. A Native AOT library can't be unloaded, so the DLL stays
loaded until the process ends. `Dispose` frees the provider, not the DLL. Loading the same
file again reuses the loaded DLL and makes a new provider.

## Things to know

- **Don't let exceptions escape.** `ProviderExport` catches everything at the boundary, so a
  provider that throws in `Start` just reports an error. But a crash in the plugin, for
  example on a thread it started, takes the host process down with it.
- **Getters must be cheap.** Hosts poll values, often many times a second.
- **Suggestions see less.** The query editor's suggestions get the expression being edited,
  and whether it failed to parse. `HardwareInfoSuggestionContext.Matches` and `.Providers`
  are empty in a plugin, because those are live objects in the host's runtime.
- **Versioning.** `ProviderAbi.Version` must match between the plugin and the host, or
  `Load` refuses the plugin.
- **One file.** Ship the plugin as a single DLL if you can. Hosts may copy only that file.
  Espmon does.

## In Espmon

In Espmon, open **Providers**, click **Add provider** and pick the DLL. Windows asks for
administrator permission. Espmon.Elevation then copies the DLL into the `providers` folder
of the install folder, locks that folder so only administrators can change it, and asks the
service to load the DLL. The service checks the folder's and the file's owner and
permissions again every time it loads a plugin, because it runs as SYSTEM.

The trash icon removes a plugin. The service deletes the file the next time it starts. To
replace a plugin with a new build, remove it, restart the Espmon service, then add the new
one. Built-in providers can be switched off but not removed. Espmon also requires a plugin's
identifier to contain no dots.
