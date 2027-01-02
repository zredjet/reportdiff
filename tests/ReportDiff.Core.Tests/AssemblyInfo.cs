// 比較コア内部の並列処理と入れ子にならないよう、同一プロセス内は逐次実行する。
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)]
