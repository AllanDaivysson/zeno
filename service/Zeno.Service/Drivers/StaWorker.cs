using System.Collections.Concurrent;

namespace Zeno.Service.Drivers;

/// <summary>
/// Thread STA dedicada que executa trabalhos em fila. A API COM do Windows Update Agent é apartment-threaded:
/// objetos (IUpdate etc.) criados aqui só podem ser usados aqui, então busca e instalação rodam nesta thread.
/// </summary>
public sealed class StaWorker : IDisposable
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;

    public StaWorker(string name)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = name };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    private void Loop()
    {
        foreach (var work in _queue.GetConsumingEnumerable())
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                Log.Error("Erro não tratado na thread STA", ex);
            }
        }
    }

    public Task<T> Run<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        // Uma busca do WUA em andamento não é interrompível; a thread é de fundo e morre com o processo.
        _thread.Join(2000);
    }
}
