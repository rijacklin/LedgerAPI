import { computed, createApp, onMounted, ref, watch } from './vendor/vue.esm-browser.prod.js';

const accountsUrl = './accounts';
const maxAmount = 9223372036854775807n;
const dateFormatter = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });

function currencyFormatter(currency) {
    return new Intl.NumberFormat(undefined, { style: 'currency', currency, currencyDisplay: 'code' });
}

function formatAmount(amount, currency) {
    const formatter = currencyFormatter(currency);
    const fractionDigits = formatter.resolvedOptions().maximumFractionDigits;
    const sign = amount < 0n ? '-' : '';
    const digits = (amount < 0n ? -amount : amount).toString().padStart(fractionDigits + 1, '0');
    const decimal = fractionDigits
        ? `${digits.slice(0, -fractionDigits)}.${digits.slice(-fractionDigits)}`
        : digits;
    return formatter.format(sign + decimal);
}

function amountInMinorUnits(input, fractionDigits) {
    const match = /^(\d+)(?:[.,](\d+))?$/.exec(input);
    if (!match || (match[2]?.length ?? 0) > fractionDigits) {
        throw new Error(fractionDigits
            ? `Enter an amount with up to ${fractionDigits} decimal places.`
            : 'Enter a whole amount for this currency.');
    }
    const amount = BigInt(match[1] + (match[2] ?? '').padEnd(fractionDigits, '0'));
    if (amount <= 0n || amount > maxAmount) {
        throw new Error('Enter a positive amount within the ledger’s supported range.');
    }
    return amount;
}

function readAmount(key, value, context) {
    if (key !== 'amount' || typeof value !== 'number') return value;
    if (context?.source) return BigInt(context.source);
    if (Number.isSafeInteger(value)) return BigInt(value);
    throw new Error('Update your browser to view this amount at full precision.');
}

async function request(url, failureMessage, options) {
    const response = await fetch(url, options);
    if (response.ok) return JSON.parse(await response.text(), readAmount);

    const problem = await response.json().catch(() => null);
    const validation = Object.values(problem?.errors ?? {}).flat().join(' ');
    const error = new Error(problem?.detail || validation || failureMessage);
    error.status = response.status;
    throw error;
}

createApp({
    setup() {
        const accounts = ref([]);
        const accountId = ref('');
        const activeAccount = computed(() => accounts.value.find(account => account.id === accountId.value));
        const loadingAccounts = ref(true);
        const accountsError = ref('');
        const savingAccount = ref(false);
        const accountName = ref('');
        const accountCurrency = ref('');
        const accountError = ref('');

        const transactions = ref([]);
        const charges = computed(() => transactions.value.filter(transaction => transaction.type === 'Charge'));
        const loadingHistory = ref(false);
        const historyError = ref('');
        let historyRequest;

        const type = ref('Charge');
        const amount = ref('');
        const originalTransactionId = ref('');
        const savingTransaction = ref(false);
        const transactionError = ref('');
        const transactionStatus = ref('');
        const pendingKeys = new Map();
        const fractionDigits = computed(() => currencyFormatter(activeAccount.value.currency)
            .resolvedOptions().maximumFractionDigits);
        const amountPlaceholder = computed(() => fractionDigits.value
            ? `0.${'0'.repeat(fractionDigits.value)}`
            : '0');

        async function loadAccounts() {
            loadingAccounts.value = true;
            accountsError.value = '';
            try {
                // The account picker needs every account, so follow the cursor to the last page.
                const loaded = [];
                let cursor = null;
                do {
                    const query = new URLSearchParams({ limit: '200' });
                    if (cursor) query.set('cursor', cursor);
                    const page = await request(`${accountsUrl}?${query}`, 'Could not load accounts.');
                    loaded.push(...page.items);
                    cursor = page.nextCursor;
                } while (cursor);
                accounts.value = loaded;
                accountId.value = accounts.value[0]?.id ?? '';
            } catch (error) {
                accountsError.value = error.message;
            } finally {
                loadingAccounts.value = false;
            }
        }

        async function createAccount() {
            savingAccount.value = true;
            accountError.value = '';
            try {
                const account = await request(accountsUrl, 'Could not create the account.', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        name: accountName.value,
                        currency: accountCurrency.value.toUpperCase(),
                    }),
                });
                accounts.value.push(account);
                accounts.value.sort((first, second) => first.name.localeCompare(second.name));
                accountId.value = account.id;
                accountName.value = '';
                accountCurrency.value = '';
            } catch (error) {
                accountError.value = error.message;
            } finally {
                savingAccount.value = false;
            }
        }

        async function loadHistory() {
            historyRequest?.abort();
            const controller = new AbortController();
            historyRequest = controller;
            loadingHistory.value = true;
            historyError.value = '';
            try {
                const history = await request(
                    `${accountsUrl}/${accountId.value}/transactions`,
                    'Could not load transactions. Refresh to try again.',
                    { signal: controller.signal },
                );
                if (!controller.signal.aborted) {
                    transactions.value = history.reverse();
                    if (!charges.value.some(charge => charge.id === originalTransactionId.value)) {
                        originalTransactionId.value = '';
                    }
                }
            } catch (error) {
                if (!controller.signal.aborted) historyError.value = error.message;
            } finally {
                if (!controller.signal.aborted) loadingHistory.value = false;
            }
        }

        async function createTransaction() {
            transactionError.value = '';
            transactionStatus.value = '';
            savingTransaction.value = true;
            let draft;
            try {
                const url = `${accountsUrl}/${accountId.value}/transactions`;
                const body = JSON.stringify({
                    type: type.value,
                    amount: amountInMinorUnits(amount.value, fractionDigits.value).toString(),
                    currency: activeAccount.value.currency,
                    originalTransactionId: type.value === 'Refund' ? originalTransactionId.value : null,
                });

                // Keep the same key when retrying a draft after an uncertain response.
                draft = `${url}\n${body}`;
                const key = pendingKeys.get(draft) ?? crypto.getRandomValues(new Uint32Array(4)).join('-');
                pendingKeys.set(draft, key);
                const transaction = await request(url, 'Could not record the transaction.', {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', 'Idempotency-Key': key },
                    body,
                });
                pendingKeys.delete(draft);
                if (!transactions.value.some(entry => entry.id === transaction.id)) {
                    const nextEntry = transactions.value.findIndex(entry => entry.createdAt <= transaction.createdAt);
                    transactions.value.splice(nextEntry === -1 ? transactions.value.length : nextEntry, 0, transaction);
                }
                amount.value = '';
                originalTransactionId.value = '';
                transactionStatus.value = `${transaction.type} recorded.`;
            } catch (error) {
                if (error.status >= 400 && error.status < 500) pendingKeys.delete(draft);
                transactionError.value = error.message;
            } finally {
                savingTransaction.value = false;
            }
        }

        watch(accountId, () => {
            transactions.value = [];
            type.value = 'Charge';
            amount.value = '';
            originalTransactionId.value = '';
            transactionError.value = '';
            transactionStatus.value = '';
            loadHistory();
        });
        onMounted(loadAccounts);

        return {
            accounts, accountId, activeAccount, loadingAccounts, accountsError, loadAccounts,
            accountName, accountCurrency, savingAccount, accountError, createAccount,
            transactions, charges, loadingHistory, historyError, loadHistory,
            type, amount, originalTransactionId, amountPlaceholder, savingTransaction,
            transactionError, transactionStatus, createTransaction, formatAmount,
            formatDate: value => dateFormatter.format(new Date(value)),
        };
    },
}).mount('#dashboard');
