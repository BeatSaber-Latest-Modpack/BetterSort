using SiraUtil.Logging;
using SiraUtil.Web;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterSort.Accuracy.External {

  public class UnifiedImporter(
    SiraLog logger, List<IScoreSource> importers, IAccuracyRepository repository,
    ILeaderboardId boardId, IHttpService http, IProgressBar progress) : IDisposable {
    private readonly CancellationTokenSource _disposal = new();
    private int _totalPages;
    private int _fetchedPages;

    public async Task CollectOrImport() {
      string? importReason = await GetImportReason().ConfigureAwait(false);
      if (importReason != null) {
        logger.Info(importReason);
        try {
          await ImportAndSave().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposal.IsCancellationRequested) {
          logger.Info("Import is canceled because the menu is restarting.");
        }
      }
    }

    public void Dispose() {
      _disposal.Cancel();
    }

    public async Task<string?> GetImportReason() {
      var data = await repository.LoadWithMetadata().ConfigureAwait(false);
      if (data == null) {
        return "Local history is not found. Import from online.";
      }

      var breakingChangeVersion = new Version(2, 2);
      if (Version.TryParse(data.Version, out var version) && version < breakingChangeVersion) {
        return $"There are breaking changes between {data.Version} and {breakingChangeVersion}. Reimport from online.";
      }

      return null;
    }

    private async Task ImportAndSave() {
      var records = await CollectRecordsFromOnline().ConfigureAwait(false);
      _disposal.Token.ThrowIfCancellationRequested();
      await repository.Save(records).ConfigureAwait(false);
    }

    public async Task<SorterData> CollectRecordsFromOnline() {
      var records = await ImportRecords().ConfigureAwait(false);
      var bests = records.Select(record => new BestRecord($"custom_level_{record.SongHash?.ToUpperInvariant()}", record.Mode, record.Difficulty, record.Accuracy));
      var sorterData = AccuracyRepository.GetSorterData(bests);
      return sorterData;
    }

    private async Task<string?> GetJsonWithRetry(string url, string description) {
      int rateLimitCount = 0;
      for (int i = 0; i < 3; i++) {
        _disposal.Token.ThrowIfCancellationRequested();
        var response = await http.GetAsync(url, cancellationToken: _disposal.Token).ConfigureAwait(false);
        _disposal.Token.ThrowIfCancellationRequested();

        if (response.Code == 429 && rateLimitCount < 10) {
          rateLimitCount++;
          i--;
          var delay = GetRetryDelay(response);
          logger.Debug($"Rate limited on {description}. Wait {delay.TotalSeconds} seconds.");
          await Task.Delay(delay, _disposal.Token).ConfigureAwait(false);
          continue;
        }

        if (!response.Successful) {
          logger.Warn($"Request for {description} failed with status {response.Code}.");
          await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, i)), _disposal.Token).ConfigureAwait(false);
          continue;
        }

        return await response.ReadAsStringAsync().ConfigureAwait(false);
      }

      logger.Warn($"Request keeps failing. Stop collecting scores.");
      return null;
    }

    private static TimeSpan GetRetryDelay(IHttpResponse response) {
      string? value = response.Headers?
        .FirstOrDefault(x => x.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase)).Value;
      int seconds = int.TryParse(value, out int parsed) ? parsed : 10;
      return TimeSpan.FromSeconds(Math.Min(Math.Max(seconds, 1), 60));
    }

    private async Task<List<OnlineBestRecord>> ImportRecords() {
      string? playerId = await boardId.GetUserId().ConfigureAwait(false);
      if (playerId == null) {
        logger.Info("Cannot get user ID. Abort data import.");
        return [];
      }

      _totalPages = 0;
      var imports = importers.Select(x => GetPlayerBests(x, playerId)).ToArray();
      try {
        await Task.WhenAll(imports).ConfigureAwait(false);
      }
      catch (Exception ex) when (!_disposal.IsCancellationRequested) {
        logger.Error(ex);
      }

      var records = imports
        .Where(x => x.Status == TaskStatus.RanToCompletion)
        .SelectMany(x => x.Result ?? []).ToList();

      var message = new ProgressMessage("BetterSort.Accuracy", "Import finished.", "", null, TimeSpan.FromSeconds(5));
      _ = progress.SetMessage(message);
      return records;
    }

    private async Task<List<OnlineBestRecord>> GetPlayerBests(IScoreSource importer, string playerId) {
      var result = new List<OnlineBestRecord>();
      int failureCount = 0;
      bool isTotalCounted = false;
      var message = new ProgressMessage("BetterSort.Accuracy", "Importing records from BL and SS", "", 0, TimeSpan.MaxValue);

      for (int page = 1; ; page++) {
        if (failureCount > 3) {
          logger.Warn($"Too many failures. Stop importing {importer.GetType().Name} score.");
          break;
        }

        try {
#if DEBUG
          logger.Debug($"Importing {importer.GetType().Name} score page {page}.");
#endif

          string url = importer.GetRecordUrl(playerId, page);
          string? json = await GetJsonWithRetry(url, $"{importer.GetType().Name} score page {page}").ConfigureAwait(false);
          if (json == null) {
            failureCount++;
            continue;
          }

          var (records, paging, log) = importer.ToBestRecords(json);
#if DEBUG
          if (log != null) {
            logger.Debug(log);
          }
#endif
          result.AddRange(records);

          int maxPage = (int)Math.Ceiling((double)paging.Total / paging.ItemsPerPage);
          if (page >= maxPage) {
            logger.Info($"{importer.GetType().Name} score last page reached.");
            break;
          }

          _fetchedPages++;
          if (!isTotalCounted) {
            isTotalCounted = true;
            _totalPages += maxPage;
          }
          message = message with {
            Progress = $"{_fetchedPages} / {_totalPages}",
            Ratio = (float)_fetchedPages / _totalPages
          };
          _ = progress.SetMessage(message);
        }
        catch (Exception exception) when (!_disposal.IsCancellationRequested) {
          failureCount++;
          logger.Error(exception);
        }
      }

      return result;
    }
  }
}
