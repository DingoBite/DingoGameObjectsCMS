using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DingoGameObjectsCMS.AssetLibrary;

namespace DingoGameObjectsCMS.Sessions
{
    public static class RuntimeSessionContentPreparation
    {
        public static async Task<GameAssetContentGroupLease> AcquireContentGroupAsync(this RuntimeSessionLife life, string group, bool includePresentation = false)
        {
            life.RequireCurrent();
            var content = life.Context.Content;
            var acquired = await content.ContentResources.AcquireAsync(content.ContentCatalog.GetGroup(group), includePresentation, life.CancellationToken);
            if (life.IsCurrent && life.TryAddResource(acquired))
                return acquired;
            acquired.Dispose();
            throw new OperationCanceledException(life.CancellationToken);
        }

        public static async Task PrepareRequiredContentAsync(this RuntimeSessionLife life, CancellationToken cancellation = default)
        {
            life.RequireCurrent();
            using var linked = cancellation.CanBeCanceled && cancellation != life.CancellationToken ? CancellationTokenSource.CreateLinkedTokenSource(life.CancellationToken, cancellation) : null;
            var token = linked?.Token ?? life.CancellationToken;
            token.ThrowIfCancellationRequested();
            var preparation = life.GetOrCreateFeature(static _ => new RequiredSessionContent());
            if (preparation.Ready)
                return;
            var content = life.Context.Content;
            var groups = content.ContentCatalog.Request.Groups;
            var acquired = new List<GameAssetContentGroupLease>();
            try
            {
                foreach (var group in groups)
                {
                    acquired.Add(await content.ContentResources.AcquireAsync(content.ContentCatalog.GetGroup(group), false, token));
                }
                token.ThrowIfCancellationRequested();
                if (!life.IsCurrent)
                    throw new OperationCanceledException(life.CancellationToken);
                if (preparation.Ready)
                    return;
                foreach (var lease in acquired)
                {
                    if (!life.TryAddResource(lease))
                        throw new OperationCanceledException(life.CancellationToken);
                }
                preparation.Ready = true;
                acquired.Clear();
            }
            finally
            {
                foreach (var lease in acquired)
                {
                    lease.Dispose();
                }
            }
        }
    }

    internal sealed class RequiredSessionContent
    {
        internal bool Ready;
    }
}
