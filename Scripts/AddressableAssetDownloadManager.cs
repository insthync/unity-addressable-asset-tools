#if !DISABLE_ADDRESSABLES
using Cysharp.Threading.Tasks;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.Initialization;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;
using System.IO;

namespace Insthync.AddressableAssetTools
{
    public partial class AddressableAssetDownloadManager : MonoBehaviour
    {
        public string remoteConfigUrl;
        public string cachedClientConfigFileName = "cachedAddressableConfig.json";
        public AssetReferenceDownloadManagerSettings settingsAssetReference;
        [Tooltip("Resolve bundle keys directly in Unity binary catalogs. Disable for custom catalogs that do not expose every bundle using a .bundle key.")]
        public bool useBundleKeysForBuiltInCatalogs = true;
        [Min(1)]
        public int downloadBatchSize = 16;
        [Tooltip("Maximum shader variants to warm up per frame. Individual variants can still take longer than one frame.")]
        [Min(1)]
        public int shaderVariantsPerFrame = 32;
#if UNITY_6000_0_OR_NEWER
        [Tooltip("Graphics states (shader programs and pipelines) created per frame during startup warmup")]
        public int graphicsStatesPerFrame = 20;
#endif
        [Header("Events")]
        public UnityEvent onStart = new UnityEvent();
        public UnityEvent onEnd = new UnityEvent();
        public UnityEvent onFileSizeRetrieving = new UnityEvent();
        public UnityEvent<AsyncOperationStatus, System.Exception> onUnableToCheckForCatalogUpdates = new UnityEvent<AsyncOperationStatus, System.Exception>();
        public UnityEvent<List<string>, AsyncOperationStatus, System.Exception> onUnableToUpdateCatalogs = new UnityEvent<List<string>, AsyncOperationStatus, System.Exception>();
        public UnityEvent<AsyncOperationStatus, System.Exception> onUnableToLoadSettings = new UnityEvent<AsyncOperationStatus, System.Exception>();
        public UnityEvent<object, AsyncOperationStatus, System.Exception> onUnableToInitialObject = new UnityEvent<object, AsyncOperationStatus, System.Exception>();
        public AddressableAssetFileSizeEvent onFileSizeRetrieved = new AddressableAssetFileSizeEvent();
        public AddressableAssetTotalProgressEvent onDepsDownloading = new AddressableAssetTotalProgressEvent();
        public AddressableAssetTotalProgressEvent onDepsDownloaded = new AddressableAssetTotalProgressEvent();
        public AddressableAssetDownloadProgressEvent onDepsFileDownloading = new AddressableAssetDownloadProgressEvent();
        public System.Action<System.Exception> onDepsDownloadError;
        public UnityEvent onDownloadedAll = new UnityEvent();

        public long FileSize { get; protected set; } = 0;
        public int LoadedCount { get; protected set; } = 0;
        public int TotalCount { get; protected set; } = 0;
        public string CachedClientConfigPath => Path.Combine(Application.persistentDataPath, cachedClientConfigFileName);

        // Unity would create an empty instance for a serialized field, which hides that the config is not available
        [System.NonSerialized]
        public AddressableRemoteConfig _remoteConfig;

        private async void Start()
        {
            try
            {
                await StartAsync();
            }
            catch (System.OperationCanceledException) when (this == null)
            {
                // Pending operations release their handles when the manager is destroyed.
            }
            catch (System.Exception ex)
            {
                Debug.LogException(ex);
                onDepsDownloadError?.Invoke(ex);
            }
        }

        private async UniTask StartAsync()
        {
            var cancellationToken = this.GetCancellationTokenOnDestroy();
            await UniTask.Yield(cancellationToken);
            onStart?.Invoke();

            await LoadRemoteConfig(cancellationToken);

            if (_remoteConfig != null && _remoteConfig.replaceRuntimeProperties != null)
            {
                foreach (KeyValuePair<string, string> kv in _remoteConfig.replaceRuntimeProperties)
                {
                    AddressablesRuntimeProperties.SetPropertyValue(kv.Key, kv.Value);
                }
            }

            SetupCatalogTimeouts();
            await RunStep(AddressableAssetDownloadStep.Initialize, InitializeAddressables, cancellationToken);
            LogDownloadMemory("initialized");

            await RunStep(AddressableAssetDownloadStep.UpdateCatalogs, UpdateCatalogs, cancellationToken);
            AddressableAssetsManager.ClearResourceLocationCache();
            LogDownloadMemory("catalogs ready");

            // Resolve only bundle metadata, instead of expanding every asset alias.
            Debug.Log("Start assets downloading...");
            TotalCount = 1;
            await RunStep(AddressableAssetDownloadStep.DownloadBundles, async () => await DownloadAllBundles(
                Addressables.ResourceLocators,
                useBundleKeysForBuiltInCatalogs,
                Mathf.Max(1, downloadBatchSize),
                bundleStallTimeout,
                bundleRetryCount,
                OnFileSizeRetrieving,
                OnFileSizeRetrieved,
                OnDepsDownloading,
                OnDepsFileDownloading,
                OnDepsDownloaded,
                null), cancellationToken);
            LoadedCount++;

            await UniTask.Yield();
            onDownloadedAll?.Invoke();

            cancellationToken.ThrowIfCancellationRequested();
            await InitializeStartupAssets(cancellationToken);
            await UniTask.DelayFrame(1, cancellationToken: cancellationToken);
            LogDownloadMemory("startup complete");
            onEnd?.Invoke();
        }

        private void OnDestroy()
        {
            onStart?.RemoveAllListeners();
            onStart = null;
            onEnd?.RemoveAllListeners();
            onEnd = null;
            onFileSizeRetrieving?.RemoveAllListeners();
            onFileSizeRetrieving = null;
            onFileSizeRetrieved?.RemoveAllListeners();
            onFileSizeRetrieved = null;
            onDepsDownloading?.RemoveAllListeners();
            onDepsDownloading = null;
            onDepsFileDownloading?.RemoveAllListeners();
            onDepsFileDownloading = null;
            onDepsDownloaded?.RemoveAllListeners();
            onDepsDownloaded = null;
            onDepsDownloadError = null;
            onDownloadedAll?.RemoveAllListeners();
            onDownloadedAll = null;
        }

        protected virtual void OnFileSizeRetrieving()
        {
            FileSize = 0;
            onFileSizeRetrieving?.Invoke();
        }

        protected virtual void OnFileSizeRetrieved(long fileSize)
        {
            FileSize = fileSize;
            onFileSizeRetrieved?.Invoke(fileSize);
        }

        protected virtual void OnDepsDownloading()
        {
            onDepsDownloading?.Invoke(LoadedCount, TotalCount);
        }

        protected virtual void OnDepsFileDownloading(long downloadSize, long fileSize, float percentComplete)
        {
            onDepsFileDownloading?.Invoke(downloadSize, fileSize, percentComplete);
        }

        protected virtual void OnDepsDownloaded()
        {
            onDepsDownloaded?.Invoke(LoadedCount, TotalCount);
        }

        protected virtual void OnDepsDownloadError(System.Exception ex)
        {
            onDepsDownloadError?.Invoke(ex);
        }

        public static async Task<SceneInstance> DownloadAndLoadScene(
            object runtimeKey,
            LoadSceneParameters loadSceneParameters,
            System.Action onFileSizeRetrieving,
            AddressableAssetFileSizeDelegate onFileSizeRetrieved,
            System.Action onDepsDownloading,
            AddressableAssetDownloadProgressDelegate onDepsFileDownloading,
            System.Action onDepsDownloaded,
            System.Action<System.Exception> onError)
        {
            await Download(runtimeKey, onFileSizeRetrieving, onFileSizeRetrieved, onDepsDownloading, onDepsFileDownloading, onDepsDownloaded, onError);
            AsyncOperationHandle<SceneInstance> loadSceneOp = Addressables.LoadSceneAsync(runtimeKey, loadSceneParameters);
            try
            {
                while (!loadSceneOp.IsDone)
                    await UniTask.Yield();
                if (loadSceneOp.Status != AsyncOperationStatus.Succeeded)
                    throw loadSceneOp.OperationException ?? new System.Exception($"Unable to load addressable scene: {runtimeKey}");
                return loadSceneOp.Result;
            }
            catch
            {
                if (loadSceneOp.IsValid())
                    Addressables.Release(loadSceneOp);
                throw;
            }
        }

        public static async Task<GameObject> DownloadAndInstantiate(
            object runtimeKey,
            System.Action onFileSizeRetrieving,
            AddressableAssetFileSizeDelegate onFileSizeRetrieved,
            System.Action onDepsDownloading,
            AddressableAssetDownloadProgressDelegate onDepsFileDownloading,
            System.Action onDepsDownloaded,
            System.Action<System.Exception> onError)
        {
            await Download(runtimeKey, onFileSizeRetrieving, onFileSizeRetrieved, onDepsDownloading, onDepsFileDownloading, onDepsDownloaded, onError);
            return await AddressableAssetsManager.InstantiateAndOwn(() => Addressables.InstantiateAsync(runtimeKey));
        }

        public static async Task Download(
            object runtimeKey,
            System.Action onFileSizeRetrieving,
            AddressableAssetFileSizeDelegate onFileSizeRetrieved,
            System.Action onDepsDownloading,
            AddressableAssetDownloadProgressDelegate onDepsFileDownloading,
            System.Action onDepsDownloaded,
            System.Action<System.Exception> onError)
        {
            await DownloadInternal(
                () => Addressables.GetDownloadSizeAsync(runtimeKey),
                () => Addressables.DownloadDependenciesAsync(runtimeKey),
                onFileSizeRetrieving, onFileSizeRetrieved, onDepsDownloading,
                onDepsFileDownloading, onDepsDownloaded, onError);
        }

        public static async Task DownloadMany(
            IEnumerable runtimeKeys,
            System.Action onFileSizeRetrieving,
            AddressableAssetFileSizeDelegate onFileSizeRetrieved,
            System.Action onDepsDownloading,
            AddressableAssetDownloadProgressDelegate onDepsFileDownloading,
            System.Action onDepsDownloaded,
            System.Action<System.Exception> onError)
        {
            await DownloadInternal(
                () => Addressables.GetDownloadSizeAsync(runtimeKeys),
                () => Addressables.DownloadDependenciesAsync(runtimeKeys, Addressables.MergeMode.Union),
                onFileSizeRetrieving, onFileSizeRetrieved, onDepsDownloading,
                onDepsFileDownloading, onDepsDownloaded, onError);
        }

        private static async Task DownloadInternal(
            System.Func<AsyncOperationHandle<long>> getSize,
            System.Func<AsyncOperationHandle> download,
            System.Action onFileSizeRetrieving,
            AddressableAssetFileSizeDelegate onFileSizeRetrieved,
            System.Action onDepsDownloading,
            AddressableAssetDownloadProgressDelegate onDepsFileDownloading,
            System.Action onDepsDownloaded,
            System.Action<System.Exception> onError)
        {
            try
            {
                onFileSizeRetrieving?.Invoke();
                long fileSize;
                AsyncOperationHandle<long> getSizeOp = default;
                try
                {
                    getSizeOp = getSize();
                    while (!getSizeOp.IsDone)
                        await UniTask.Yield();
                    if (getSizeOp.Status != AsyncOperationStatus.Succeeded)
                        throw getSizeOp.OperationException ?? new System.Exception("Unable to get addressable download size.");
                    fileSize = getSizeOp.Result;
                }
                finally
                {
                    if (getSizeOp.IsValid())
                        Addressables.Release(getSizeOp);
                }

                onFileSizeRetrieved?.Invoke(fileSize);
                onDepsDownloading?.Invoke();
                if (fileSize > 0)
                {
                    AsyncOperationHandle downloadOp = default;
                    try
                    {
                        downloadOp = download();
                        while (!downloadOp.IsDone)
                        {
                            await UniTask.Yield();
                            if (!downloadOp.IsDone)
                            {
                                float percent = Mathf.Clamp01(downloadOp.GetDownloadStatus().Percent);
                                onDepsFileDownloading?.Invoke((long)(percent * fileSize), fileSize, percent);
                            }
                        }
                        if (downloadOp.Status != AsyncOperationStatus.Succeeded)
                            throw downloadOp.OperationException ?? new System.Exception("Unable to download addressable dependencies.");
                    }
                    finally
                    {
                        if (downloadOp.IsValid())
                            Addressables.Release(downloadOp);
                    }
                }

                onDepsFileDownloading?.Invoke(fileSize, fileSize, 1f);
                onDepsDownloaded?.Invoke();
            }
            catch (System.Exception ex)
            {
                onError?.Invoke(ex);
                throw;
            }
        }
    }
}
#endif
