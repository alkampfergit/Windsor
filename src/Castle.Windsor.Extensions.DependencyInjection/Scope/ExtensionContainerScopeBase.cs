// Copyright 2004-2020 Castle Project - http://www.castleproject.org/
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

namespace Castle.Windsor.Extensions.DependencyInjection.Scope
{
	using System;
	using System.Collections.Concurrent;
	using System.Collections.Generic;
	using Castle.Core;
	using Castle.MicroKernel;
	using Castle.MicroKernel.Lifestyle.Scoped;

	internal  abstract class ExtensionContainerScopeBase : ILifetimeScope
	{
		public static readonly string TransientMarker = "Transient";
		private static readonly Action<Burden> noAfterCreated = _ => { };

		// Lookups are lock free and a slot is added once per component: one write lock keeps a scope cheap to create.
		private readonly ConcurrentDictionary<ComponentModel, ScopedInstance> scopedInstances =
			new ConcurrentDictionary<ComponentModel, ScopedInstance>(concurrencyLevel: 1, capacity: 31);
		private readonly object burdensLock = new object();
		// Burdens in creation order, null once the scope is disposed.
		private volatile List<Burden> burdens = new List<Burden>();

		internal virtual ExtensionContainerScopeBase RootScope { get; set; }

		public virtual void Dispose()
		{
			List<Burden> toRelease;
			lock (burdensLock)
			{
				toRelease = burdens;
				burdens = null;
			}
			if (toRelease == null)
			{
				return;
			}
			scopedInstances.Clear();
			for (var i = toRelease.Count - 1; i >= 0; i--)
			{
				toRelease[i].Release();
			}
		}

		public Burden GetCachedInstance(ComponentModel model, ScopedInstanceActivationCallback createInstance)
		{
			if (burdens == null)
			{
				throw Disposed();
			}

			// Add transient's burden to scope so it gets released
			if (model.Configuration.Attributes.Get(TransientMarker) == bool.TrueString)
			{
				var transientBurden = createInstance(noAfterCreated);
				Track(transientBurden);
				return transientBurden;
			}

			var scopedInstance = scopedInstances.GetOrAdd(model, _ => new ScopedInstance());
			var scopedBurden = scopedInstance.Burden;
			if (scopedBurden != null)
			{
				return scopedBurden;
			}

			// The lock belongs to this component only: other components of the scope are never blocked by its creation.
			lock (scopedInstance)
			{
				scopedBurden = scopedInstance.Burden;
				if (scopedBurden == null)
				{
					scopedBurden = createInstance(noAfterCreated);
					Track(scopedBurden);
					scopedInstance.Burden = scopedBurden;
				}
				return scopedBurden;
			}
		}

		private void Track(Burden burden)
		{
			lock (burdensLock)
			{
				if (burdens != null)
				{
					burdens.Add(burden);
					return;
				}
			}
			// The scope was disposed while the instance was being created: nothing else will release it.
			burden.Release();
			throw Disposed();
		}

		private static ObjectDisposedException Disposed()
		{
			return new ObjectDisposedException("Scope cache was already disposed. This is most likely a bug in the calling code.");
		}

		private sealed class ScopedInstance
		{
			public volatile Burden Burden;
		}
	}
}