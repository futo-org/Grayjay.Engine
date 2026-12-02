using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Grayjay.Engine.Packages
{
    // Snapshot script inputs before starting work; marshal results back inside a V8 callback.
    internal sealed class AsyncHttp : IDisposable
    {
        private readonly V8ScriptEngine _engine;
        private readonly ScriptObject _marshal;
        private readonly CancellationTokenSource _lifetime = new();

        public AsyncHttp(V8ScriptEngine engine)
        {
            _engine = engine;
            _marshal = (ScriptObject)engine.Evaluate("(promise, convert) => promise.then(value => convert(value))");
        }

        public object Run(Func<object> work, Func<object, object> convert)
        {
            var token = _lifetime.Token;
            token.ThrowIfCancellationRequested();
            var task = Task.Run(work, token).WaitAsync(token);
            return _marshal.Invoke(false, task.ToPromise(_engine), new Func<object, object>(value =>
            {
                token.ThrowIfCancellationRequested();
                return convert(value);
            }));
        }

        public static object SnapshotBody(object body) => body switch
        {
            null => null,
            string text => text,
            byte[] bytes => bytes.ToArray(),
            IArrayBufferView view => view.GetBytes(),
            IArrayBuffer buffer => buffer.GetBytes(),
            JArray array => array.Select(x => (byte)(int)x).ToArray(),
            IJavaScriptObject array when array.Kind == JavaScriptObjectKind.Array =>
                Enumerable.Range(0, Convert.ToInt32(array.GetProperty("length")))
                    .Select(i => Convert.ToByte(array.GetProperty(i.ToString()))).ToArray(),
            _ => throw new NotImplementedException("Unsupported HTTP body type " + body.GetType().Name)
        };

        public void Dispose() => _lifetime.Cancel();
    }
}
