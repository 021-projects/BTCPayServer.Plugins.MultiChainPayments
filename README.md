# BTCPay Server — Multi-Chain Payments

Accept native EVM/TVM coins, stablecoins or any standard ERC-20/TRC-20 tokens. Non-custodial. No address management. No manual consolidation. No KYC. No fees.

![Checkout](/screenshots/Checkout.png?raw=true "Checkout UI")

## Accept stablecoins and other tokens easily
Accept USDT, USDC, USDS, USDG, RLUSD, EURC, USDe, PAXG, XAUT and virtually any standard ERC-20 or TRC-20 token directly through BTCPay Server.

No need to maintain address pools, manually distribute gas fees, or consolidate payments one by one.

Each invoice gets a unique payment address. All received funds can be collected into your main wallet in a single transaction — regardless of how many addresses received payments.

### **Supported networks**

- Avalanche
- Base
- BNB Smart Chain (BSC)
- Ethereum
- Polygon
- Tron

### **Key features**

**Accept any standard token**

Not limited to USDT. Accept USDC and other standard ERC-20 / TRC-20 tokens supported by the respective network.

**Unique address for every invoice**

Every payment gets its own address, making payment identification straightforward and eliminating address reuse between invoices.

**One-click mass withdrawals**

Collect funds from thousands of payment addresses into your main wallet in a single transaction. No need to fund individual addresses with ETH, TRX or other native tokens.

**No address pool management**

Payment addresses are deterministically generated. No manually maintained address pools, no address exhaustion, and no complicated wallet infrastructure.

**Watch-only oriented**

The system operates using public wallet addresses. Private keys are not required to generate payment addresses or monitor incoming payments.

**Exchange-friendly payments**

Customers can pay directly from exchanges or regular wallets. No smart contract interaction or special wallet permissions are required from the customer.

### **AML filtering & fund segregation**

An additional layer of control over incoming payments.

The plugin can be integrated with AML analysis services to evaluate incoming funds and identify transactions associated with high-risk sources.

Based on AML scores or other risk criteria, payments can be routed to separate collection wallets instead of your primary wallet.

This allows you to:

- Keep potentially high-risk funds isolated from your main balance.
- Apply custom AML risk thresholds.
- Separate clean and flagged payment flows.
- Maintain greater control over how incoming funds are handled.

### **Non-custodial by design**

Your funds remain under your control.

The plugin does not act as a custodian, hold customer funds, or require you to entrust your private keys to a third party nor your server.

Payment addresses are generated deterministically using the `WalletAddressFactory` smart contract, while the collection of funds is initiated by the merchant using their own wallet. The code for `WalletAddressFactory` is public, and you can verify it yourself.

Avalanche: [0x9673ed25fc5f310c1b983f453d7271c921985023](https://snowtrace.io/address/0x9673ED25Fc5F310c1b983f453d7271C921985023)

Base: [0x9673ed25fc5f310c1b983f453d7271c921985023](https://basescan.org/address/0x9673ED25Fc5F310c1b983f453d7271C921985023)

BNB Smart Chain (BSC): [0x9673ed25fc5f310c1b983f453d7271c921985023](https://bscscan.com/address/0x9673ED25Fc5F310c1b983f453d7271C921985023)

Ethereum: [0x9673ed25fc5f310c1b983f453d7271c921985023](https://etherscan.io/address/0x9673ed25fc5f310c1b983f453d7271c921985023)

Polygon: [0x9673ed25fc5f310c1b983f453d7271c921985023](https://polygonscan.com/address/0x9673ED25Fc5F310c1b983f453d7271C921985023)

Tron: [TNUqz8GcwXLmKmjAvnErzDQN9WoMppDRRv](https://tronscan.org/contract/TNUqz8GcwXLmKmjAvnErzDQN9WoMppDRRv)

## Support

Email: martin@gnz.is

BTCPay Telegram Community: [@btcpayserver](https://t.me/btcpayserver)