# Installation

## Preamble

The plugin only includes native tokens of supported networks: AVAX, BNB, ETH, POL, and TRX. To add tokens such as USDT, USDC, and others, you will need to add their smart contract addresses in the plugin settings.

This repository includes a ready-to-import file containing three basic tokens — USDT, USDC, and WBTC — across different networks. The instructions below explain how to import them.

After installation, it is also recommended to switch from public RPC providers to dedicated ones to increase rate limits. You can use either your own node server or a third-party RPC provider.

## Wallet Configuration

In the left navigation menu, under **Wallets**, you will see the newly added networks: Avalanche, BNB, Base, and others.

This guide uses Avalanche as an example. The configuration process is identical for all other networks.

1. Click **Avalanche** in the wallet list.

![Wallets Navigation](./screenshots/WalletsNavAvalancheTip.png?raw=true "Wallets Navigation")

2. Enter your wallet address in the **Your wallet** field and enable the **Enabled** switch. Use a wallet you control and can sign smart contract transactions with. Withdrawals are only possible from the wallet used for payment. Never use an exchange or custodial wallet.

![Avalanche Settings](./screenshots/AvalancheSettingsTip.png?raw=true "Avalanche Settings")

3. Click **Save**.

## RPC Provider Configuration

Below are some recommended RPC providers that offer free API access after account registration.

### Base, Ethereum, and Polygon

[drpc.org](https://drpc.org/) has proven to be a reliable option for these networks. They also provide a [guide to getting access to a dedicated RPC endpoint](https://drpc.org/docs/gettingstarted/createaccount).

Simply copy your RPC URL and paste it into the wallet settings in BTCPay Server.

### Tron

By default, the plugin uses the trongrid.io RPC API. To increase the rate limits, you will need to [get your own API key](https://www.trongrid.io/).

Once you have your API key, add a custom header in the RPC settings:

![Tron Pro API Key Tip](./screenshots/TronProApiKeyTip.png?raw=true "Tron Pro API Key Tip")

### Avalanche and BNB Smart Chain

The default RPC rate limits should be sufficient for these networks. Although the default BNB Smart Chain RPC may occasionally experience issues, our observations suggest that this does not significantly affect functionality.

### Free RPC Providers

[Chainlist.org](https://chainlist.org/) can help you find public RPC endpoints.

## Adding Basic Tokens: USDT, USDC, and WBTC

1. Download the [usdt-usdc-wbtc.json](./tokens/usdt-usdc-wbtc.json?raw=true) file.

2. In the BTCPay Server header, click the console icon and select **Fungible Tokens** from the dropdown menu.

![Fungible Tokens Nav Tip](./screenshots/FungibleTokensNavTip.png?raw=true "Fungible Tokens Nav Tip")

3. Click **Import** and select the downloaded `usdt-usdc-wbtc.json` file.

![Fungible Tokens Import Tip](./screenshots/FungibleTokensImportTip.png?raw=true "Fungible Tokens Import Tip")

4. If the import is successful, you will be prompted to restart the server. Click **Restart now** to load the newly added tokens into the BTCPay registries as available payment methods.

![Restart Block](./screenshots/RestartBlock.png?raw=true "Restart Block")

The imported tokens will then become available for activation across all stores in your BTCPay instance.

### Activating Tokens

The list of available payment tokens is configured separately for each store.

Newly added tokens are disabled by default. After importing them, you will also need to activate them in the **Fungible Tokens** settings for each individual network.

1. In the left navigation menu, under **Wallets**, click the desired network. A sub-navigation menu will appear.
2. In the sub-navigation menu, select **Fungible Tokens**.
3. Enable the tokens you want to use by toggling the corresponding switches.

![Fungible Tokens Store Settings](./screenshots/FungibleTokensStoreSettings.png?raw=true "Fungible Tokens Store Settings")