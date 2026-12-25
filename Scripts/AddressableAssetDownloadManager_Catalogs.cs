#if !DISABLE_ADDRESSABLES
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.Networking;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace Insthync.AddressableAssetTools
{
    public partial class AddressableAssetDownloadManager
    {
        private readonly HashSet<string> _loadedCatalogUrls = new HashSet<string>();

        private async UniTask LoadRemoteConfig(CancellationToken cancellationToken)
        {
            _remoteConfig = null;
            if (!string.IsNullOrWhiteSpace(remoteConfigUrl))
            {
                string url = AppendQuery(remoteConfigUrl, $"time={DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond}"
                    + $"&platform={Application.platform}"
                    + $"&version={Application.version}"
                    + $"&unity_version={Application.unityVersion}");

                using (UnityWebRequest webRequest = UnityWebRequest.Get(url))
                {
                    webRequest.timeout = remoteConfigTimeout;
                    webRequest.SetRequestHeader("User-Agent", $"{Application.identifier}/{Application.version} (Unity {Application.unityVersion}; {Application.platform})");

                    UnityWebRequestAsyncOperation asyncOp = webRequest.SendWebRequest();
                    while (!asyncOp.isDone)
                        await UniTask.Yield(cancellationToken);
                    if (webRequest.result == UnityWebRequest.Result.Success)
                    {
                        string dataAsJson = webRequest.downloadHandler.text;
                        Debug.Log($"Found addressable remote config. {dataAsJson}");
                        _remoteConfig = ParseRemoteConfig(dataAsJson, "remote");
                        if (_remoteConfig != null)
                            CacheRemoteConfig(dataAsJson);
                    }
                    else
                    {
                        Debug.LogError($"Not found addressable remote config. ({url}) ({webRequest.error})");
                    }
                }
            }

            // Use the last known config when the remote one is not available
            if (_remoteConfig == null && File.Exists(CachedClientConfigPath))
            {
                try
                {
                    _remoteConfig = ParseRemoteConfig(File.ReadAllText(CachedClientConfigPath), "cached");
                }
                catch (Exception ex)
                {
                    Debug.LogError($"Unable to read cached config data {ex.Message}\n{ex.StackTrace}");
                }
            }
        }

        private static AddressableRemoteConfig ParseRemoteConfig(string json, string source)
        {
            try
            {
                return JsonConvert.DeserializeObject<AddressableRemoteConfig>(json);
            }
            catch (JsonException ex)
            {
                Debug.LogError($"Unable to read {source} config data {ex.Message}\n{ex.StackTrace}");
                return null;
            }
        }

        private void CacheRemoteConfig(string json)
        {
            try
            {
                File.WriteAllText(CachedClientConfigPath, json);
            }
            catch (Exception ex)
            {
                // The downloaded config is still usable
                Debug.LogError($"Unable to cache remote config data {ex.Message}\n{ex.StackTrace}");
            }
        }

        private static string AppendQuery(string url, string query)
        {
            return url.Contains("?") ? $"{url}&{query}" : $"{url}?{query}";
        }

        private async UniTask InitializeAddressables()
        {
            Debug.Log("Initializing addressable.");
            AsyncOperationHandle<IResourceLocator> handle = Addressables.InitializeAsync(false);
            try
            {
                await handle.Task;
                // The handle is already released if something else started the initialization, a loaded catalog means it succeeded
                bool succeeded = handle.IsValid() ? handle.Status == AsyncOperationStatus.Succeeded : Addressables.ResourceLocators.Any();
                // Addressables does not initialize again after a failure
                if (!succeeded)
                    throw new AddressableAssetRestartRequiredException("Unable to initialize addressables.", handle.IsValid() ? handle.OperationException : null);
            }
            finally
            {
                if (handle.IsValid())
                    Addressables.Release(handle);
            }
        }

        private async UniTask LoadRemoteConfigCatalogs()
        {
            if (_remoteConfig == null || _remoteConfig.catalogUrls == null)
                return;
            Debug.Log("Reading remote config and catalogs.");
            foreach (string catalogUrl in _remoteConfig.catalogUrls)
            {
                if (_loadedCatalogUrls.Contains(catalogUrl))
                    continue;
                string url = AppendQuery(catalogUrl, $"time={DateTime.Now.Ticks / TimeSpan.TicksPerMillisecond}");
                AsyncOperationHandle<IResourceLocator> handle = Addressables.LoadContentCatalogAsync(url, false);
                try
                {
                    await handle.Task;
                    if (handle.Status != AsyncOperationStatus.Succeeded)
                        throw handle.OperationException ?? new Exception($"Unable to load catalog: {catalogUrl}");
                    _loadedCatalogUrls.Add(catalogUrl);
                }
                finally
                {
                    if (handle.IsValid())
                        Addressables.Release(handle);
                }
            }
        }

        private async UniTask UpdateCatalogs()
        {
            await LoadRemoteConfigCatalogs();

            Debug.Log("Checking for catalog updates.");
            List<string> catalogsToUpdate;
            AsyncOperationHandle<List<string>> checkHandle = Addressables.CheckForCatalogUpdates(false);
            try
            {
                await checkHandle.Task;
                if (checkHandle.Status != AsyncOperationStatus.Succeeded)
                {
                    onUnableToCheckForCatalogUpdates?.Invoke(checkHandle.Status, checkHandle.OperationException);
                    throw checkHandle.OperationException ?? new Exception("Unable to check for catalog updates.");
                }
                catalogsToUpdate = new List<string>(checkHandle.Result);
            }
            finally
            {
                if (checkHandle.IsValid())
                    Addressables.Release(checkHandle);
            }

            if (catalogsToUpdate.Count == 0)
                return;

            AsyncOperationHandle<List<IResourceLocator>> updateHandle = Addressables.UpdateCatalogs(true, catalogsToUpdate, false);
            // The operation never completes when a catalog fails to download, so its dependencies have to be observed too
            var dependencies = new List<AsyncOperationHandle>();
            updateHandle.GetDependencies(dependencies);
            while (!updateHandle.IsDone)
            {
                await UniTask.Yield();
                if (updateHandle.IsDone)
                    break;
                foreach (AsyncOperationHandle dependency in dependencies)
                {
                    if (!dependency.IsValid() || !dependency.IsDone || dependency.Status != AsyncOperationStatus.Failed)
                        continue;
                    Exception dependencyException = dependency.OperationException;
                    onUnableToUpdateCatalogs?.Invoke(catalogsToUpdate, dependency.Status, dependencyException);
                    // Release the failed download on behalf of the stuck operation, otherwise a retry gets the same cached failure
                    Addressables.Release(dependency);
                    throw new Exception("Unable to download updated catalogs.", dependencyException);
                }
            }

            try
            {
                if (updateHandle.Status != AsyncOperationStatus.Succeeded)
                {
                    onUnableToUpdateCatalogs?.Invoke(catalogsToUpdate, updateHandle.Status, updateHandle.OperationException);
                    throw updateHandle.OperationException ?? new Exception("Unable to update catalogs.");
                }
            }
            finally
            {
                if (updateHandle.IsValid())
                    Addressables.Release(updateHandle);
            }
        }
    }
}
#endif
