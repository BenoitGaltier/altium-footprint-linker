# Import Australie pour Altium 365

Application locale portable pour Windows x64. Décompressez l’archive et lancez **AustralianComponentImport.exe**. L’exécutable ouvre l’interface dans le navigateur par défaut. Gardez la console ouverte pendant le travail. L’interface et la lecture des fichiers s’exécutent sur le poste. Une connexion à Altium 365 est nécessaire pour scanner la bibliothèque Global et pour appliquer les modifications.

## Utilisation

1. Connectez le workspace Global avec son adresse et un token API autorisé à lire et modifier les composants, créer des empreintes et les associer. Un token Footprint Linker déjà enregistré pour cette adresse peut être réutilisé. Fermez Footprint Linker si son processus est déjà ouvert, car les deux applications partagent le journal d’import et le coffre de tokens chiffré du poste.
2. Choisissez le dossier contenant **ComponentSupplierInformation.xlsx**, **ComponentDefinitions_withHeader.xlsx** et **anz_altium_resources**. Le chemin standard sous Téléchargements est proposé.
3. Lancez **Scanner Global**. Le tableau contient tous les composants visibles par le token. Filtrez les lignes par état ou recherchez une description, un Item ou une empreinte. Les empreintes trouvées s’ouvrent dans un aperçu 2D multicouche et 3D selon la géométrie disponible.
4. Cochez les composants voulus et cliquez sur **Vérifier la sélection**. La confirmation affiche l’adresse du workspace, le nombre de champs AUS_ID à renseigner et d’associations à ajouter. Elle ouvre ensuite l’action **Appliquer dans Global**.
5. Le résultat détaille les modifications vérifiées et les opérations à reprendre. Vous pouvez exporter un rapport JSON. Un nouveau scan permet de reprendre les composants restant à traiter après un import partiel.

## Correspondance et import

- La colonne **Description** australienne est comparée aux champs **Description** et **Value** du workspace Global. Le rapprochement tient compte des abréviations, de l’ordre des mots, des références fabricant et des équivalences d’unités, par exemple **100 nF** et **0,1 µF** ou **4K7** et **4,7 kΩ**. Les caractéristiques explicites incompatibles, comme un autre nominal, un boîtier différent ou une tension différente, écartent la proposition.
- Le tableau indique le texte australien, le champ Global et les indices concordants. Une proposition forte est présélectionnée comme Item lorsque les éléments concordants la distinguent des autres. Une valeur seule, des alternatives proches, une variante de référence ou un désaccord entre **Value** et **Description** nécessitent de choisir l’Item dans le tableau. La case du composant et la confirmation finale restent nécessaires dans tous les cas.
- **Item** fournit la valeur textuelle de **AUS_ID**. **Item_ID** sert à retrouver les empreintes des colonnes **Footprint 1**, **Footprint 2** et **Footprint 3**. Une correspondance textuelle de l’Item_ID est prioritaire. Si Excel a supprimé les zéros en tête dans le second classeur, une valeur numérique équivalente est acceptée lorsqu’elle identifie un seul Item_ID. La valeur d’origine du premier classeur est exportée et écrite.
- L’application recherche le nom interne de l’empreinte dans les **.PcbLib** du sous-dossier de ressources et de ses descendants. Les copies binaires identiques sont dédupliquées. Les fichiers d’historique ZIP ne sont pas parcourus. Les empreintes introuvables ou présentes dans plusieurs fichiers différents sont signalées. Les autres empreintes disponibles peuvent être associées au composant.
- L’application renseigne **AUS_ID** comme paramètre d’item via la mutation Altium **desUpdateComponentItemParameters**, avec conservation des autres paramètres. Une valeur existante identique est acceptée. Une valeur différente, plusieurs valeurs ou un champ vide au niveau révision demandent une vérification manuelle. L’application relit le paramètre après écriture. [Référence Altium 365](https://docs.developer.altium.com/platform-api-docs/reference/library-management/operations/mutations/des-update-component-item-parameters/)
- Pour la destination de l’empreinte, l’application privilégie le dossier de l’empreinte par défaut du composant. Elle peut aussi déduire le dossier des associations ou du chemin du composant. Choisissez un dossier de secours avant le scan pour les cas où ces règles ne donnent pas de dossier unique.
- L’application ajoute les modèles après les associations existantes. Elle vérifie le composant, son paramètre, la destination et la signature du fichier avant l’ajout. L’API effectue les opérations individuellement. Une interruption peut produire un résultat partiel ou incertain. Le journal chiffré et la rubrique de vérification permettent la reprise. [Référence Altium 365](https://docs.developer.altium.com/platform-api-docs/reference/library-management/operations/mutations/des-add-footprint-to-component/)

## Développement

Sur Windows avec le SDK .NET 10 et Node.js, initialisez les sous-modules, installez les dépendances web puis lancez les tests et la publication.

    git submodule update --init --recursive
    npm ci
    ./scripts/test.ps1
    ./scripts/publish.ps1 -Australian

Le mode est également accessible depuis un build standard avec l’option **--australian**. Les tests incluent des classeurs et des PcbLib synthétiques, ainsi qu’un serveur Altium simulé. Pour contrôler vos fichiers locaux en lecture seule lors des tests, définissez la variable **AUSTRALIAN_IMPORT_CHECK_DIR** avec leur dossier. Les classeurs et bibliothèques d’entreprise ne sont pas nécessaires au CI.
