using System;

namespace SekaiGacha
{
    // 只控制结算画面的显示，不执行扣款或发放贴纸。
    [Serializable]
    public struct GachaResultConfig
    {
        public const int FixedGainedSealCount = 10;
        public const long DefaultSealCount = 10;
        public const long DefaultPaidCrystals = 0;
        public const long DefaultFreeCrystals = 2640;
        public const long DefaultRespinCost = 3000;

        public long SealCount, PaidCrystals, FreeCrystals, RespinCost;
        public ulong TotalCrystals => (ulong)Math.Max(0L, PaidCrystals) + (ulong)Math.Max(0L, FreeCrystals);
        public static GachaResultConfig Default => new GachaResultConfig(DefaultSealCount, DefaultPaidCrystals, DefaultFreeCrystals, DefaultRespinCost);

        public GachaResultConfig(long sealCount, long paidCrystals, long freeCrystals, long respinCost)
        {
            SealCount = sealCount;
            PaidCrystals = paidCrystals;
            FreeCrystals = freeCrystals;
            RespinCost = respinCost;
        }

        public GachaResultConfig Sanitized() => new GachaResultConfig(
            Math.Max(0L, SealCount), Math.Max(0L, PaidCrystals), Math.Max(0L, FreeCrystals), Math.Max(0L, RespinCost));
    }
}
