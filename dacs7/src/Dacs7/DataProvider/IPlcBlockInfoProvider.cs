// Copyright (c) Benjamin Proemmer. All rights reserved.
// See License in the project root for license information.

using Dacs7.Metadata;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Dacs7.DataProvider
{
    /// <summary>
    /// Optional provider of the block metadata a <see cref="Dacs7Server"/> reports to its clients
    /// (the user data block functions "get block info", "list blocks" and "list blocks of type").
    /// Assign it to <see cref="Dacs7Server.BlockInfoProvider"/>, or let the <see cref="IPlcDataProvider"/> given to
    /// the server implement it as well.
    /// Without a provider the server behaves like a plc without blocks: a block info request is answered with the
    /// parameter error 0xD209 ("block not found"), the block counts are zero and the block lists are empty.
    /// </summary>
    public interface IPlcBlockInfoProvider
    {
        /// <summary>
        /// Returns the metadata of one block, or null if the block does not exist.
        /// For an unknown block the server answers with the parameter error 0xD209, like a plc does.
        /// </summary>
        /// <param name="type">The requested block type.</param>
        /// <param name="number">The requested block number.</param>
        Task<IPlcBlockInfo> GetBlockInfoAsync(PlcBlockType type, int number);

        /// <summary>
        /// Returns all blocks of the given type (number, flags and language are used), or an empty sequence.
        /// The server also derives the block counts from it.
        /// </summary>
        /// <param name="type">The requested block type.</param>
        Task<IEnumerable<IPlcBlockInfo>> GetBlocksAsync(PlcBlockType type);
    }
}
