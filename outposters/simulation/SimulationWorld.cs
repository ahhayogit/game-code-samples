using System.Collections.Generic;

namespace Outposters.Simulation
{
    /// <summary>
    /// Host simülasyon dünyası: saf state + kayıtlı sistemler. Render/Input'a bağımlı DEĞİL
    /// (asmdef seviyesinde de zorlanır — Outposters.Simulation yalnızca Outposters.Core'a referans verir).
    /// Tüm otoriter hesap burada yapılır (SP'de lokal host, MP'de gerçek host).
    /// </summary>
    public sealed class SimulationWorld
    {
        readonly List<ISimulationSystem> _systems = new List<ISimulationSystem>();
        ushort _nextNetId = 1;

        /// <summary>
        /// O an aktif local oyuncunun input'u. (İskelet — MP'de bu, oyuncu başına input buffer'a genişler.)
        /// Sistemler buradan okur; kaynağın lokal mi ağ mı olduğunu bilmezler.
        /// </summary>
        public InputCommand LocalInput { get; private set; }

        public IReadOnlyList<ISimulationSystem> Systems => _systems;

        public void Register(ISimulationSystem system) => _systems.Add(system);

        public void SetLocalInput(in InputCommand cmd) => LocalInput = cmd;

        /// <summary>Yeni dinamik objeye kalıcı netId atar (host yetkisi).</summary>
        public NetId AllocateNetId() => new NetId(_nextNetId++);

        public void Tick(float dt, uint tick)
        {
            // Sistemler kayıt sırasıyla tick'lenir — deterministik sıra önemli (replay/reconciliation).
            for (int i = 0; i < _systems.Count; i++)
                _systems[i].Tick(dt, tick);
        }
    }
}
