using BetterSort.Accuracy.External;
using BetterSort.Accuracy.Test.Mocks;
using BetterSort.Common.Test;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using SiraUtil.Web;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Zenject;

namespace BetterSort.Accuracy.Test {

  [TestClass]
  public class ImportRateLimitTest {
    private readonly Mock<IHttpService> _http = new();
    private readonly InMemoryJsonRepository _repository;
    private readonly UnifiedImporter _importer;
    private int _calls;

    public ImportRateLimitTest() {
      var container = new DiContainer();
      container.Install<MockEnvironmentInstaller>();
      container.BindInstance(_http.Object);
      container.BindInterfacesAndSelfTo<InMemoryJsonRepository>().AsSingle();
      container.BindInterfacesAndSelfTo<AccuracyRepository>().AsSingle();
      container.BindInterfacesAndSelfTo<MockId>().AsSingle();
      container.BindInterfacesAndSelfTo<MockProgress>().AsSingle();
      container.BindInterfacesAndSelfTo<BeatleaderBest>().AsSingle();
      container.BindInterfacesAndSelfTo<UnifiedImporter>().AsSingle();
      _importer = container.Resolve<UnifiedImporter>();
      _repository = container.Resolve<InMemoryJsonRepository>();
    }

    [TestMethod]
    public async Task TestRateLimitIsWaitedOut() {
      string json = File.ReadAllText(@"..\..\Data\beatleader_scores.json").Replace("1849", "8");
      SetResponse(() => ++_calls <= 4 ? RateLimited("1") : new MockHttpResponse { Code = 200, Successful = true, Response = json });

      var data = await _importer.CollectRecordsFromOnline().ConfigureAwait(false);

      Assert.AreEqual(5, _calls);
      Assert.IsTrue(data.Any());
    }

    [TestMethod]
    public async Task TestDisposeStopsImport() {
      SetResponse(() => { _calls++; return RateLimited("60"); });

      var import = _importer.CollectOrImport();
      _importer.Dispose();

      Assert.AreSame(import, await Task.WhenAny(import, Task.Delay(5000)).ConfigureAwait(false));
      await import.ConfigureAwait(false);
      Assert.IsNull(_repository.Json);
    }

    private static MockHttpResponse RateLimited(string seconds) {
      return new() { Code = 429, Successful = false, Headers = new() { ["retry-after"] = seconds } };
    }

    private void SetResponse(Func<IHttpResponse> respond) {
      _http.Setup(x => x.GetAsync(It.IsAny<string>(), It.IsAny<IProgress<float>?>(), It.IsAny<CancellationToken?>()))
        .ReturnsAsync(respond);
    }
  }
}
