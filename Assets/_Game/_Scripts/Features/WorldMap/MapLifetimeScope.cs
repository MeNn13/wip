using System;
using UnityEngine;
using VContainer;
using VContainer.Unity;
using Warfront.Core.Input;

namespace Warfront.Maps
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(EarthOrbitCamera))]
    [DefaultExecutionOrder(-5000)]
    public sealed class MapLifetimeScope : LifetimeScope
    {
        protected override void Configure(IContainerBuilder builder)
        {
            var orbit = GetComponent<EarthOrbitCamera>();
            builder.Register<IMapInput>(_ => MapInput.FromProject(), Lifetime.Scoped);
            builder.RegisterComponent(orbit);

            // Базовая сцена без локального экспорта использует только управление камерой.
            if (!orbit.Globe) return;
            if (orbit.Globe.TryGetComponent<EarthMapSurface>(out var surface))
                builder.RegisterComponent(surface);
            if (!TryGetComponent<EarthMapInspector>(out var inspector)) return;

            builder.RegisterInstance<IMapGrid>(orbit.Globe.GetComponent<EarthMapLines>());
            builder.RegisterInstance<IMapLabels>(GetComponent<EarthMapLabels>());
            // Тяжёлый индекс нужен только при первом запросе сведений об участке.
            builder.Register<IMapQuery>(_ => new EarthMapQuery(), Lifetime.Scoped);
            builder.Register(c => new Lazy<IMapQuery>(() => c.Resolve<IMapQuery>()), Lifetime.Scoped);
            builder.RegisterComponent(inspector);
        }
    }
}
