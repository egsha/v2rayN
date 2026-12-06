namespace ServiceLib.Services.CoreConfig;

public partial class CoreConfigSingboxService
{
    private void GenExperimental()
    {
        //if (_config.guiItem.enableStatistics)
        {
            _coreConfig.experimental ??= new Experimental4Sbox();
            _coreConfig.experimental.clash_api = new Clash_Api4Sbox()
            {
                external_controller = $"{Global.Loopback}:{AppManager.Instance.StatePort2}",
                // G-13: секрет обязателен — иначе любой локальный процесс (T3) читает соединения
                // и переключает узлы через loopback API. Тот же секрет приложение присылает само.
                secret = ClashApiEndpoint.Secret,
            };
        }

        if (_config.CoreBasicItem.EnableCacheFile4Sbox)
        {
            _coreConfig.experimental ??= new Experimental4Sbox();
            _coreConfig.experimental.cache_file = new CacheFile4Sbox()
            {
                enabled = true,
                path = Utils.GetBinPath("cache.db"),
                store_fakeip = context.SimpleDnsItem.FakeIP == true
            };
        }
    }
}
